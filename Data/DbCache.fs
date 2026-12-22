module GameTime.Data.DbCache

open System
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Nerdbank.MessagePack
open PolyType
open PolyType.ReflectionProvider

open GameTime.Data.Entities

let appMessagePackSerializer = MessagePackSerializer().WithAssumedDateTimeKind(DateTimeKind.Utc)

/// the current time as CacheItem.ExpiresAt counts it: unix seconds, UTC
let nowUnixSeconds () = DateTimeOffset.UtcNow.ToUnixTimeSeconds()

/// <summary>
/// stores newItem under key and version; with a ttl, reads treat it as missing once the ttl has passed, and
/// purgeExpired deletes it
/// </summary>
let inline addToCache<'T> (dbContext: DbContext) key version (ttl: TimeSpan option) (newItem: 'T)=
    task {
        // In read-only mode, values are computed on every request instead of stored
        if not dbContext.IsReadOnly then
            let typeShape = ReflectionTypeShapeProvider.Default.GetTypeShapeOrThrow<'T>()
            PreserveRecordFields<'T>
            let value = appMessagePackSerializer.Serialize(&newItem, typeShape)
        
            let conn = dbContext.GetConnection()
        
            use command = conn.CreateCommand()
            command.CommandText <-
                """
                    insert or replace into CacheItem
                    (Id, Version, Data, ExpiresAt)
                    values ($id, $version, zeroblob($length), $expiresAt);

                    select last_insert_rowid();
                """
        
            command.Parameters.AddWithValue("$id", key) |> ignore
            command.Parameters.AddWithValue("$version", version) |> ignore
            command.Parameters.AddWithValue("$length", value.Length) |> ignore
            
            let expiresAt: obj =
                match ttl with
                | Some t -> DateTimeOffset.UtcNow.Add(t).ToUnixTimeSeconds()
                | None -> DBNull.Value
            command.Parameters.AddWithValue("$expiresAt", expiresAt) |> ignore
        
            let! rowidBox = command.ExecuteScalarAsync()
            let rowid = rowidBox |> Convert.ToInt64
        
            use writeStream = new SqliteBlob(conn, "CacheItem", "Data", rowid)
            do! writeStream.WriteAsync(value)
    }

let inline getOrCreateFromCache<'T> (dbContext: DbContext) (key: string) (version: int) (ttl: TimeSpan option) (value: unit -> Task<'T>) =
    task {
        let conn = dbContext.GetConnection()
        
        use command = conn.CreateCommand()
        command.CommandText <-
            """
                select Id, Version, Data
                from CacheItem
                where Id = $id and Version = $version
                  and (ExpiresAt is null or ExpiresAt > $now)
            """
        
        command.Parameters.AddWithValue("$id", key) |> ignore
        command.Parameters.AddWithValue("$version", version) |> ignore
        command.Parameters.AddWithValue("$now", nowUnixSeconds ()) |> ignore
        
        use! reader = command.ExecuteReaderAsync()
        
        let typeShape = ReflectionTypeShapeProvider.Default.GetTypeShapeOrThrow<'T>()
        PreserveRecordFields<'T>
        
        let mutable item = None
        
        while reader.Read() do
            use readStream = reader.GetStream(2)
            item <- appMessagePackSerializer.Deserialize<'T>(readStream, typeShape) |> Some
        
        match item with
        | Some i ->
            return i
        | None ->
            let! newItem = value()
            do! addToCache dbContext key version ttl newItem
            
            return newItem
    }

let inline bulkGetFromCache<'T> (dbContext: DbContext) (keys: string list) (version: int) =
    task {
        let conn = dbContext.GetConnection()
        
        use command = conn.CreateCommand()
        
        let idParams =
            keys
            |> List.mapi (fun i _ -> $"$id{i}")
            |> fun s -> String.Join(",", s)
        
        command.CommandText <-
            $"""
                select Id, Version, Data
                from CacheItem
                where Id in ({idParams}) and Version = $version
                  and (ExpiresAt is null or ExpiresAt > $now)
            """
        
        keys
        |> List.iteri (fun i key ->
            command.Parameters.AddWithValue($"$id{i}", key) |> ignore)
                       
        command.Parameters.AddWithValue("$version", version) |> ignore
        command.Parameters.AddWithValue("$now", nowUnixSeconds ()) |> ignore
        
        let typeShape = ReflectionTypeShapeProvider.Default.GetTypeShapeOrThrow<'T>()
        PreserveRecordFields<'T>
        
        use! reader = command.ExecuteReaderAsync()
        
        let mutable items = Map.empty
        
        while reader.Read() do
            let id = reader.GetString(0)
            use readStream = reader.GetStream(2)
            let item = appMessagePackSerializer.Deserialize<'T>(readStream, typeShape)
            items <- items.Add(id, item)
            
        return items
    }

/// <summary>
/// deletes the entries whose ttl has passed and returns how many it deleted; in read-only mode it deletes nothing
/// </summary>
let purgeExpired (dbContext: DbContext) =
    task {
        if dbContext.IsReadOnly then
            return 0
        else
            use command = dbContext.GetConnection().CreateCommand()
            command.CommandText <-
                """
                    delete from CacheItem
                    where ExpiresAt <= $now
                """
            
            command.Parameters.AddWithValue("$now", nowUnixSeconds ()) |> ignore
            
            return! command.ExecuteNonQueryAsync()
    }
