namespace GameTime.Fetching

open System.Collections.Generic
open System.Text.Json

open GameTime.Data

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

module MissingGames =
    /// <summary>
    /// the IDs that GameTime has no entry for, loaded or not
    /// </summary>
    let find (dbContext: DbContext) (ids: int array) =
        task {
            // language=sql
            let! known =
                dbContext.GetConnection().QueryAsync<int>(
                    "SELECT Id FROM Game WHERE Id IN (SELECT value FROM json_each(@Ids))",
                    {| Ids = JsonSerializer.Serialize(ids) |})
            let known = HashSet<int>(known)

            return ids |> Array.filter (known.Contains >> not)
        }
