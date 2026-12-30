[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.LinkedGamesTests

open Dapper
open Giraffe.ViewEngine
open Xunit

open GameTime.Data
open GameTime.Games
open GameTime.Games.LinkedGamesQuery

let private linked (id: int) (title: string) (minPlayers: int) (maxPlayers: int) =
    { Id = id
      Title = Some title
      YearPublished = Some 2020
      BoxMinPlayers = Some minPlayers
      BoxMaxPlayers = Some maxPlayers }

/// The page of a loaded game for 1 to this many players
let private render (maxPlayers: int) (expansions: LinkedGame list) (baseGames: LinkedGame list) =
    let noTable = Seq.singleton (Seq.singleton "")

    ListingView.Render(
        id = 1,
        pathBase = "/base",
        status = "Loaded",
        title = "Shown",
        year = None,
        minPlayers = Some 1,
        maxPlayers = Some maxPlayers,
        updatedAt = "Never",
        playCount = 0,
        totalPlays = 0,
        averagePlayTime = 0.0,
        percentileTable = noTable,
        monthlyPlayTable = noTable,
        playerCountRatingTable = noTable,
        timeLeft = None,
        otherGamesAheadOfThisOne = None,
        usersRated = None,
        bayesAverageRating = None,
        averageWeight = None,
        expansions = expansions,
        baseGames = baseGames
    )
    |> RenderView.AsString.htmlDocument
    |> System.Net.WebUtility.HtmlDecode

[<Fact>]
let ``links are found from both sides, most owned first, even to games that aren't loaded`` () =
    task {
        ScratchDatabase.connectionString.Value |> ignore
        use db = new DbContext()
        let run (sql: string) = db.GetConnection().Execute sql |> ignore

        try
            run "insert into Game (Id, Title, YearPublished, BoxMinPlayers, BoxMaxPlayers, Owned, AddedAt, UpdateTouchedAt, FetchedPlays, TotalPlays)
                 values (8301, 'Base', 2017, 1, 4, 900, '2020-01-01', '2020-01-01', 0, 0),
                        (8302, 'Promo', null, null, null, null, '2020-01-01', '2020-01-01', 0, 0),
                        (8303, 'Big expansion', 2020, 1, 6, 500, '2020-01-01', '2020-01-01', 0, 0)"
            run "insert into GameExpansion (GameId, ExpansionId) values (8301, 8302), (8301, 8303), (8309, 8303)"

            let! expansions = getExpansions db 8301
            Assert.Equal<int list>([ 8303; 8302 ], expansions |> List.map _.Id)
            Assert.Equal({ linked 8303 "Big expansion" 1 6 with YearPublished = Some 2020 }, expansions.Head)

            let! baseGames = getBaseGames db 8303
            Assert.Equal<(int * string option) list>(
                [ 8301, Some "Base"; 8309, None ],
                baseGames |> List.map (fun g -> g.Id, g.Title))

            let! none = getBaseGames db 8301
            Assert.Empty none
        finally
            run "delete from Game where Id between 8301 and 8309"
            run "delete from GameExpansion where GameId between 8301 and 8309"
    }

[<Fact>]
let ``added player counts are the ones only the expansion covers`` () =
    let added (baseMin, baseMax) (expansionMin, expansionMax) =
        ListingView.AddedPlayerCounts(Some baseMin, Some baseMax, Some expansionMin, Some expansionMax)

    Assert.Equal(Some "5–6", added (1, 4) (1, 6))
    Assert.Equal(Some "5–6", added (1, 4) (5, 6))
    Assert.Equal(Some "5", added (2, 4) (2, 5))
    Assert.Equal(Some "1", added (2, 4) (1, 4))
    Assert.Equal(Some "1", added (2, 4) (1, 1))
    Assert.Equal(Some "1, 5–6", added (2, 4) (1, 6))
    Assert.Equal(None, added (1, 4) (1, 4))
    Assert.Equal(None, added (1, 4) (2, 3))
    // 0 is unknown
    Assert.Equal(None, added (0, 0) (1, 6))
    Assert.Equal(None, added (1, 4) (0, 0))
    Assert.Equal(None, ListingView.AddedPlayerCounts(None, None, Some 1, Some 6))

[<Fact>]
let ``a game's page links to its expansions, and an expansion's page to its base games`` () =
    let basePage = render 4 [ linked 2 "Bigger" 1 6; linked 3 "Unknown" 0 0 ] []
    Assert.Contains("<h2>Expansions</h2>", basePage)
    Assert.DoesNotContain("Expansion for", basePage)
    Assert.Contains("""<a href="/base/game/2">Bigger (2020)</a></td><td>1 to 6 players (adds 5–6)</td>""", basePage)
    Assert.Contains("""<a href="/base/game/3">Unknown (2020)</a></td><td>—</td>""", basePage)

    let notLoaded = { Id = 5; Title = None; YearPublished = None; BoxMinPlayers = None; BoxMaxPlayers = None }
    let expansionPage = render 6 [] [ linked 4 "Smaller" 1 4; notLoaded ]
    Assert.Contains("<h2>Expansion for</h2>", expansionPage)
    Assert.DoesNotContain("<h2>Expansions</h2>", expansionPage)
    Assert.Contains("""<a href="/base/game/4">Smaller (2020)</a></td><td>1 to 4 players (this adds 5–6)</td>""", expansionPage)
    Assert.Contains("""<a href="/base/game/5">Game #5</a></td><td>—</td>""", expansionPage)

    let unlinked = render 4 [] []
    Assert.DoesNotContain("Expansion", unlinked)

[<Fact>]
let ``only linked games after the tenth are folded`` () =
    let page count = render 4 [ for i in 1..count -> linked (100 + i) $"Expansion {i}" 1 4 ] []
    Assert.DoesNotContain("<details>", page 10)

    let folded = page 11
    let fold = folded.IndexOf "<details><summary>Show 1 more</summary>"
    Assert.True(fold > 0)
    Assert.True(folded.IndexOf "/game/110\"" < fold)
    Assert.True(folded.IndexOf "/game/111\"" > fold)
