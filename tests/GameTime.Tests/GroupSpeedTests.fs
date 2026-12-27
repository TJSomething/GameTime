[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.GroupSpeedTests

open Dapper
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.HttpResults
open Microsoft.Data.Sqlite
open Xunit

open GameTime.Controllers
open GameTime.Data
open GameTime.Services
open GameTime.Services.Internal

let times = [ 10, 30; 25, 60; 50, 60; 75, 60; 90, 120 ]

[<Theory>]
[<InlineData(20, 5.0)>] // below everything stored
[<InlineData(45, 17.5)>] // between two
[<InlineData(60, 50.0)>] // the middle of a tie
[<InlineData(90, 82.5)>]
[<InlineData(500, 95.0)>] // above everything stored
let ``a play's percentile comes from the logged times around it`` (minutes: int, expected: float) =
    Assert.Equal(expected, (GroupSpeed.percentileOf times minutes).Value, 6)

[<Fact>]
let ``the estimate starts near typical and moves with more games, not repeats`` () =
    let estimate plays = (GroupSpeed.estimate plays).Value
    let one = estimate [ 1, 90.0 ]
    let repeated = estimate [ for _ in 1..5 -> 1, 90.0 ]
    let five = estimate [ for id in 1..5 -> id, 90.0 ]

    Assert.InRange(one, 60.0, 70.0)
    Assert.Equal(one, repeated, 6)
    Assert.InRange(five, 75.0, 85.0)
    Assert.Equal(50.0, estimate [ 1, 10.0; 2, 90.0 ], 6)
    Assert.Equal(None, GroupSpeed.estimate [])

[<Fact>]
let ``plays are compared at their player count, and the search only offers games that can be`` () =
    task {
        // At 3 players, since the finder tests search every game at 4
        use conn = new SqliteConnection(ScratchDatabase.connectionString.Value)
        let! _ =
            conn.ExecuteAsync
                """insert into Game (Id, Title, AddedAt, UpdateFinishedAt, FetchedPlays, TotalPlays, ItemType)
                   values (2001, '100% Speedy <Game>', '2020-01-01', '2026-12-15 12:00:00', 0, 0, 'boardgame'),
                          (2002, '1000 Speedy Unplayed', '2020-01-01', '2026-12-15 12:00:00', 0, 0, 'boardgame');
                   insert into PlayAmountStats (GameId, Month, PlayerCount, UniquePlayers, MinutesPlayed, PlayCount)
                   values (2001, null, 3, 9, 0, 100), (2001, null, 5, 9, 0, 3), (2002, null, 3, 1, 0, 1);
                   insert into PlayTimePercentile (GameId, PlayerCount, Percentile, PlayTime)
                   values (2001, 3, 10, 30), (2001, 3, 50, 61), (2001, 3, 90, 120), (2001, 5, 50, 77)"""

        use db = new DbContext()
        let config = { PathBase = ""; BggFrontendToken = ""; BggBackendToken = ""; BggRequestDelay = 2000; ReadOnly = false }
        let controller = SpeedController(db, Unchecked.defaultof<GameFetcherService>, config)

        let content (result: IResult) = (result :?> ContentHttpResult).ResponseContent
        let results (query: string) =
            task {
                let context = DefaultHttpContext()
                context.Request.QueryString <- QueryString(query)
                let! result = controller.Results(context)
                return content result
            }

        let! compared = results "?plays=2001-3-61"
        Assert.Contains("61 min", compared)
        Assert.Contains("Longer than about 50% of plays", compared)
        Assert.Contains("/?players=3&amp;speed=typical", compared)
        Assert.Contains("100% Speedy &lt;Game&gt;", compared)

        let! tooFew = results "?plays=2001-5-61"
        Assert.Contains("Not counted: 3 logged", tooFew)
        Assert.DoesNotContain("Your group's speed", System.Net.WebUtility.HtmlDecode tooFew)

        // A blank in the first play doesn't shift the second one's numbers
        let! blank = results "?plays=2001-3-_2001-3-120"
        Assert.Contains("Fill in players and minutes", blank)
        Assert.Contains("Longer than about 90% of plays", blank)

        // A mangled link still opens, with the plays that can be read
        let! mangled = results "?plays=x-3-61_2001-3_2001-3-61-9__2001-3-120"
        Assert.Contains("Longer than about 90% of plays", mangled)
        Assert.Contains("based on 1 game.", mangled)
        let! empty = results ""
        Assert.Contains("Add a play", empty)

        // Of a user's plays, only those that can be compared are listed
        let play players minutes =
            { GameId = 2001; Players = players; Minutes = minutes; Date = "2026-12-01"; Names = [| "Ann <3" |] }
        do! DbCache.set db BggUserPlays.Cache "Someone"
                { Username = "Someone"; Found = true; Total = 900; Read = 500; Plays = [| play 3 45; play 5 46 |] }
        let! userPlays = controller.UserPlays(" someone ")
        let userPlays = content userPlays
        Assert.Contains("1 of the latest 500 of 900 entries", userPlays)
        Assert.Contains("data-minutes=\"45\"", userPlays)
        Assert.DoesNotContain("data-minutes=\"46\"", userPlays)
        Assert.Contains("Ann &lt;3", userPlays)

        // Punctuation is ignored, so the % isn't a wildcard
        let! literal = controller.Games("100% sp")
        Assert.Contains("data-game=\"2001\"", content literal)
        let! wildcard = controller.Games("1%speedy")
        Assert.DoesNotContain("data-game", content wildcard)
        let! onlyPunctuation = controller.Games("%")
        Assert.DoesNotContain("data-game", content onlyPunctuation)
        let! accented = controller.Games("spéedy game")
        Assert.Contains("data-game=\"2001\"", content accented)
        let! unplayed = controller.Games("unplayed")
        Assert.DoesNotContain("data-game", content unplayed)
    }

[<Fact>]
let ``the search puts an exact title first, then the most rated, skipping games without enough plays`` () =
    task {
        use conn = new SqliteConnection(ScratchDatabase.connectionString.Value)

        // IDs go up as ratings go down for even games and the other way for odd ones, so neither gives the order away.
        // 2100 is the exact title and the least rated; every third game after it has too few plays.
        let games =
            [ for i in 1..30 ->
                  {| Id = 2100 + i
                     Title = $"Orderly {i}"
                     UsersRated = (if i % 2 = 0 then 1000 - i else 100 + i)
                     PlayCount = (if i % 3 = 0 then 19 else 20) |} ]

        let! _ =
            conn.ExecuteAsync(
                """insert into Game (Id, Title, AddedAt, UpdateFinishedAt, FetchedPlays, TotalPlays, ItemType, UsersRated)
                   values (@Id, @Title, '2020-01-01', '2026-12-15 12:00:00', 0, 0, 'boardgame', @UsersRated);
                   insert into PlayAmountStats (GameId, Month, PlayerCount, UniquePlayers, MinutesPlayed, PlayCount)
                   values (@Id, null, 3, 9, 0, @PlayCount)""",
                {| Id = 2100; Title = "Orderly"; UsersRated = 1; PlayCount = 20 |} :: games
            )

        let expected =
            games
            |> List.filter (fun g -> g.PlayCount >= 20)
            |> List.sortByDescending _.UsersRated
            |> List.map _.Id
            |> List.truncate (GroupSpeedQuery.MAX_MATCHES - 1)

        use db = new DbContext()
        let! found = GroupSpeedQuery(db).SearchGames("orderly")
        Assert.Equal<int list>(2100 :: expected, found |> List.map _.Id)
    }
