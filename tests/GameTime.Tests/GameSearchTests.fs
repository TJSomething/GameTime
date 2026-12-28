[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.GameSearchTests

open Dapper
open Microsoft.AspNetCore.Http.HttpResults
open Microsoft.Data.Sqlite
open Xunit

open GameTime.Common
open GameTime.Data
open GameTime.Data.Entities
open GameTime.Fetching
open GameTime.Games

[<Fact>]
let ``searching by ID lists games that are loaded or could be, but not other BGG items`` () =
    task {
        use conn = new SqliteConnection(ScratchDatabase.connectionString.Value)
        let! _ =
            conn.ExecuteAsync
                """insert into Game (Id, Title, YearPublished, AddedAt, UpdateFinishedAt, FetchedPlays, TotalPlays, ItemType)
                   values (1001, 'Cats & Dogs', 1995, '2020-01-01', '2026-12-15 12:00:00', 0, 0, 'boardgameexpansion'),
                          (1002, 'A Video Game', 1995, '2020-01-01', '2026-12-15 12:00:00', 0, 0, null)"""

        use db = new DbContext()

        let search readOnly id =
            task {
                let config = { PathBase = ""; BggFrontendToken = ""; BggBackendToken = ""; BggRequestDelay = 2000; ReadOnly = readOnly }
                // The fetcher is null: looking an ID up mustn't start a fetch
                let! result = GameController(db, Unchecked.defaultof<GameFetcherService>, config).SearchResult(id)
                return
                    match result with
                    | :? ContentHttpResult as content -> Some content.ResponseContent
                    | _ -> None
            }

        let! loaded = search false 1001
        Assert.Equal(Some """<li><a href="game/1001">Cats &amp; Dogs (1995)</a></li>""", loaded)
        let! notLoaded = search false 1003
        Assert.Equal(Some """<li><a href="game/1003">Game #1003</a></li>""", notLoaded)

        let! videoGame = search false 1002
        let! prototype = search false Game.UNPUBLISHED_PROTOTYPE_ID
        let! zero = search false 0
        let! notLoadedReadOnly = search true 1003
        Assert.Equal<string option list>([ None; None; None; None ], [ videoGame; prototype; zero; notLoadedReadOnly ])
    }
