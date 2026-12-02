module GameTime.Data.DbCache

open System
open System.Diagnostics
open System.Threading.Tasks
open System.Text.Json
open Microsoft.Extensions.Logging
open Nerdbank.MessagePack
open PolyType
open PolyType.ReflectionProvider

open Dapper.FSharp.SQLite

open GameTime.Data.Entities
        
let inline addToCache<'T> (dbContext: DbContext) key version (newItem: 'T)=
    task {
        let serializer = MessagePackSerializer().WithAssumedDateTimeKind(DateTimeKind.Utc)
        let typeShape = ReflectionTypeShapeProvider.Default.GetTypeShapeOrThrow<'T>()
        PreserveRecordFields<'T>
        let value = serializer.Serialize(&newItem, typeShape)
        
        let newItemRow = { Id = key
                           Version = version
                           Value = Convert.ToBase64String(value) }
        
        let! _ =
            insert {
                into dbContext.CacheItem
                value newItemRow
            } |> dbContext.GetConnection().InsertOrReplaceAsync
        ()
    }

let inline getOrCreateFromCache<'T> (dbContext: DbContext) (key: string) (version: int) (value: unit -> Task<'T>) =
    task {
        let conn = dbContext.GetConnection()
        
        let! existingItemResult =
            select {
                for item in dbContext.CacheItem do
                where (item.Id = key && item.Version = version)
            } |> conn.SelectAsync<CacheItem>
            
        let serializer = MessagePackSerializer().WithAssumedDateTimeKind(DateTimeKind.Utc)
        let typeShape = ReflectionTypeShapeProvider.Default.GetTypeShapeOrThrow<'T>()
        PreserveRecordFields<'T>
        
        let foundItem =
            existingItemResult
            |> Seq.tryHead
            |> Option.bind (fun row ->
                try
                    serializer.Deserialize(Convert.FromBase64String(row.Value), typeShape)
                    |> Some
                with
                | :? JsonException -> None)
            
        match foundItem with
        | Some item ->
            return item
        | None ->
            let! newItem = value()
            do! addToCache dbContext key version newItem
            
            return newItem
    }

let inline bulkGetFromCache<'T> (logger: ILogger) (dbContext: DbContext) (keys: string list) (version: int) =
    task {
        let conn = dbContext.GetConnection()
        
        let startTime = Stopwatch.GetTimestamp()
        logger.LogInformation($"[bulkGetFromCache] start {Stopwatch.GetElapsedTime(startTime)}")
        
        let! existingItemResult =
            select {
                for item in dbContext.CacheItem do
                where (isIn item.Id keys && item.Version = version)
            } |> conn.SelectAsync<CacheItem>
            
        logger.LogInformation($"[bulkGetFromCache] fetched from DB {Stopwatch.GetElapsedTime(startTime)}")
        
        let serializer = MessagePackSerializer().WithAssumedDateTimeKind(DateTimeKind.Utc)
        let typeShape = ReflectionTypeShapeProvider.Default.GetTypeShapeOrThrow<'T>()
        PreserveRecordFields<'T>
        
        logger.LogInformation($"[bulkGetFromCache] built decoder {Stopwatch.GetElapsedTime(startTime)}")
        
        logger.LogInformation($"[bulkGetFromCache] decoded cached values {Stopwatch.GetElapsedTime(startTime)}")

        return
            existingItemResult
            |> Seq.map (fun row -> (row.Id, serializer.Deserialize(Convert.FromBase64String(row.Value), typeShape)))
            |> Map.ofSeq
    }
