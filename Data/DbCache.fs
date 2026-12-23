/// <summary>
/// values kept in the CacheItem table, each described by a CacheEntry: how its key is built, its format version and
/// how long it lives
/// </summary>
[<RequireQualifiedAccess>]
module GameTime.Data.DbCache

open System
open System.IO
open System.Threading.Tasks
open Nerdbank.MessagePack
open PolyType
open PolyType.ReflectionProvider

open GameTime.Data.Entities

/// <summary>
/// one kind of cached value. Define it once, next to the code that owns it, so every read and write of that kind
/// agrees on its key, version and lifetime. A record used as 'T must be CLIMutable: without a parameterless constructor,
/// PolyType builds it through ValueTuple fields that trimming removes, so caching it fails only in published builds.
/// </summary>
type CacheEntry<'K, 'T> =
    { /// The CacheItem.Id for a key; it must never collide with another entry's
      Key: 'K -> string
      /// Bump when 'T changes shape: rows of another version read as missing
      Version: int
      /// How long a value lives after it's written; None never expires
      Ttl: TimeSpan option }

let appMessagePackSerializer = MessagePackSerializer().WithAssumedDateTimeKind(DateTimeKind.Utc)

/// the current time as CacheItem.ExpiresAt counts it: unix seconds, UTC
let nowUnixSeconds () = DateTimeOffset.UtcNow.ToUnixTimeSeconds()

/// <summary>
/// reads the live rows for the given IDs and version, passing each ID and its data to handle. Public only because the
/// inline functions below use it; call those instead.
/// </summary>
let readRows (dbContext: DbContext) (ids: string list) (version: int) (handle: string -> Stream -> unit) =
    task {
        if not ids.IsEmpty then
            use command = dbContext.GetConnection().CreateCommand()

            let idParams = ids |> List.mapi (fun i _ -> $"$id{i}") |> String.concat ","

            command.CommandText <-
                $"""
                    select Id, Data
                    from CacheItem
                    where Id in ({idParams}) and Version = $version
                      and (ExpiresAt is null or ExpiresAt > $now)
                """

            ids |> List.iteri (fun i id -> command.Parameters.AddWithValue($"$id{i}", id) |> ignore)
            command.Parameters.AddWithValue("$version", version) |> ignore
            command.Parameters.AddWithValue("$now", nowUnixSeconds ()) |> ignore

            use! reader = command.ExecuteReaderAsync()

            while reader.Read() do
                use stream = reader.GetStream(1)
                handle (reader.GetString(0)) stream
    }

/// <summary>
/// stores serialized data under an ID, replacing what was there; in read-only mode it stores nothing, so values are
/// computed on every request instead. Public only because the inline functions below use it; call those instead.
/// </summary>
/// <param name="lockTimeoutSeconds">how long to wait if the database is locked, or None for the usual time</param>
let writeRow
    (dbContext: DbContext)
    (id: string)
    (version: int)
    (ttl: TimeSpan option)
    (lockTimeoutSeconds: int option)
    (data: byte array)
    =
    task {
        if not dbContext.IsReadOnly then
            use command = dbContext.GetConnection().CreateCommand()
            lockTimeoutSeconds |> Option.iter (fun seconds -> command.CommandTimeout <- seconds)

            // One statement, so that failing partway can't leave a row without its data
            command.CommandText <-
                """
                    insert or replace into CacheItem
                    (Id, Version, Data, ExpiresAt)
                    values ($id, $version, $data, $expiresAt)
                """

            let expiresAt: obj =
                match ttl with
                | Some t -> DateTimeOffset.UtcNow.Add(t).ToUnixTimeSeconds()
                | None -> DBNull.Value

            command.Parameters.AddWithValue("$id", id) |> ignore
            command.Parameters.AddWithValue("$version", version) |> ignore
            command.Parameters.AddWithValue("$data", data) |> ignore
            command.Parameters.AddWithValue("$expiresAt", expiresAt) |> ignore

            let! _ = command.ExecuteNonQueryAsync()
            ()
    }

/// <summary>
/// writeRow, but giving up after a second if the database is locked. Public only because the inline functions below
/// use it; call those instead.
/// </summary>
let tryWriteRow (dbContext: DbContext) (id: string) (version: int) (ttl: TimeSpan option) (data: byte array) =
    task {
        try
            do! writeRow dbContext id version ttl (Some 1) data
        with DbError.DatabaseLocked ->
            ()
    }

/// a value as writeRow takes it. Public only because the inline functions below use it.
let inline serialize<'T> (value: 'T) =
    let typeShape = ReflectionTypeShapeProvider.Default.GetTypeShapeOrThrow<'T>()
    PreserveRecordFields<'T>
    appMessagePackSerializer.Serialize(&value, typeShape)

/// <summary>
/// the cached values for the keys that have one, by key; missing, expired and other-version values are left out
/// </summary>
let inline getMany<'K, 'T when 'K: comparison> (dbContext: DbContext) (entry: CacheEntry<'K, 'T>) (keys: 'K list) =
    task {
        let typeShape = ReflectionTypeShapeProvider.Default.GetTypeShapeOrThrow<'T>()
        PreserveRecordFields<'T>

        let keysById = keys |> List.map (fun k -> entry.Key k, k) |> Map.ofList
        let mutable values = Map.empty

        do!
            readRows dbContext (keysById |> Map.keys |> List.ofSeq) entry.Version (fun id stream ->
                let value = appMessagePackSerializer.Deserialize<'T>(stream, typeShape)
                values <- values.Add(keysById[id], value))

        return values
    }

/// <summary>
/// the cached value for the key, or None if it's missing, expired or another version
/// </summary>
let inline tryGet<'K, 'T when 'K: comparison> (dbContext: DbContext) (entry: CacheEntry<'K, 'T>) (key: 'K) =
    task {
        let! values = getMany dbContext entry [ key ]
        return values.TryFind key
    }

/// <summary>
/// stores the value for the key; it reads as missing once the entry's ttl has passed, and purgeExpired deletes it
/// </summary>
let inline set<'K, 'T> (dbContext: DbContext) (entry: CacheEntry<'K, 'T>) (key: 'K) (value: 'T) =
    writeRow dbContext (entry.Key key) entry.Version entry.Ttl None (serialize value)

/// <summary>
/// like set, but for a request, which can do without storing the value: if the database is locked, it doesn't
/// </summary>
let inline trySet<'K, 'T> (dbContext: DbContext) (entry: CacheEntry<'K, 'T>) (key: 'K) (value: 'T) =
    tryWriteRow dbContext (entry.Key key) entry.Version entry.Ttl (serialize value)

/// <summary>
/// the cached value for the key, or else the one create makes, which is stored for next time if the database isn't
/// locked
/// </summary>
let inline getOrCreate<'K, 'T when 'K: comparison>
    (dbContext: DbContext)
    (entry: CacheEntry<'K, 'T>)
    (key: 'K)
    (create: unit -> Task<'T>)
    =
    task {
        match! tryGet dbContext entry key with
        | Some value -> return value
        | None ->
            let! value = create ()
            do! trySet dbContext entry key value
            return value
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
