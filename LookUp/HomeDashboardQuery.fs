namespace GameTime.LookUp

open GameTime.Data
open GameTime.Data.Entities

// This can't be opened before Data or the app crashes
open Dapper
open Dapper.FSharp.SQLite

[<CLIMutable>]
type GameListReport = { Games: Game seq }
[<CLIMutable>]
type GameCountReport = { Count: int64 }

/// The look-up page's game lists, each cached as a GameListReport
type DashboardList =
    | RecentGames
    | RandomGames

type HomeDashboardQuery(dbContext: DbContext) =
    member this.gameCount () =
        task {
            let conn = dbContext.GetConnection()

            let! gameCountResult =
                select {
                    for g in dbContext.Game do
                        count "*" "Value"
                }
                |> conn.SelectAsync<{| Value: int64 |}>
                
            let count =
                gameCountResult
                |> Seq.tryHead
                |> Option.map _.Value
                |> Option.defaultValue -1
            
            return { Count = count }
        }

    member this.recentGames () =
        task {
            let conn = dbContext.GetConnection()
            // A local: Dapper.FSharp can't read a static member inside the query
            let prototypeId = Game.UNPUBLISHED_PROTOTYPE_ID
           
            let! games =
                select {
                    for g in dbContext.Game do
                        where (isNotNullValue g.UpdateFinishedAt)
                        andWhere (isNotNullValue g.Title)
                        // Board games and expansions only, like the finder
                        andWhere (isNotNullValue g.ItemType)
                        andWhere (g.Id <> prototypeId)
                        orderByDescending g.UpdateFinishedAt
                        take 0 10
                }
                |> conn.SelectAsync<Game>
            
            return { Games = games }
        }
    
    member this.randomGames () =
        task {
            let conn = dbContext.GetConnection()
           
            let! ids = RandomGames.pickByPlays dbContext 10 true
            let! games = conn.QueryAsync<Game>("select * from Game where Id in @Ids", {| Ids = ids |})
            PreserveRecordFields<Game>
            
            // In the order they were picked, since the query returns them by Id
            return { Games = games |> Seq.sortBy (fun g -> List.findIndex ((=) g.Id) ids) |> Seq.toList }
        }
