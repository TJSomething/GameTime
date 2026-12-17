module GameTime.Data.DbCache

open System
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Nerdbank.MessagePack
open PolyType
open PolyType.ReflectionProvider

open GameTime.Data.Entities

let appMessagePackSerializer = MessagePackSerializer().WithAssumedDateTimeKind(DateTimeKind.Utc)
        
let inline addToCache<'T> (dbContext: DbContext) key version (newItem: 'T)=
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
                    (Id, Version, Data)
                    values ($id, $version, zeroblob($length));

                    select last_insert_rowid();
                """
        
            command.Parameters.AddWithValue("$id", key) |> ignore
            command.Parameters.AddWithValue("$version", version) |> ignore
            command.Parameters.AddWithValue("$length", value.Length) |> ignore
        
            let! rowidBox = command.ExecuteScalarAsync()
            let rowid = rowidBox |> Convert.ToInt64
        
            use writeStream = new SqliteBlob(conn, "CacheItem", "Data", rowid)
            do! writeStream.WriteAsync(value)
    }

let inline getOrCreateFromCache<'T> (dbContext: DbContext) (key: string) (version: int) (value: unit -> Task<'T>) =
    task {
        let conn = dbContext.GetConnection()
        
        use command = conn.CreateCommand()
        command.CommandText <-
            """
                select Id, Version, Data
                from CacheItem
                where Id = $id and Version = $version
            """
        
        command.Parameters.AddWithValue("$id", key) |> ignore
        command.Parameters.AddWithValue("$version", version) |> ignore
        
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
            do! addToCache dbContext key version newItem
            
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
            """
        
        keys
        |> List.iteri (fun i key ->
            command.Parameters.AddWithValue($"$id{i}", key) |> ignore)
                       
        command.Parameters.AddWithValue("$version", version) |> ignore
        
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
