/// What gets fetched when there's nothing else to do, and what finding it costs
[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.IdlePickerTests

open System
open System.Threading
open System.Xml.Linq
open Xunit

open GameTime.Data
open GameTime.Data.Entities
open GameTime.Fetching

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

/// Adds a game whose last fetch finished this many days ago
let private addGame (db: DbContext) (id: int) (daysAgo: int) =
    let finished = DateTime.Now.AddDays(float -daysAgo)

    db.GetConnection().Execute(
        "insert or replace into Game (Id, Title, AddedAt, UpdateTouchedAt, UpdateFinishedAt, FetchedPlays, TotalPlays, UpdateVersion)
         values (@Id, 'Game', @Finished, @Finished, @Finished, 1, 1, @Version)",
        {| Id = id; Finished = finished; Version = Game.CURRENT_VERSION |})
    |> ignore

let private items (ids: int list) =
    let items = ids |> List.map (fun id -> $"""<item id="{id}"/>""") |> String.concat ""
    XDocument.Parse $"<items>{items}</items>"

/// A BGG where the hot list and every user's plays have these games, and searches find nothing. Everyone's latest
/// plays are the page asked for first.
type private FakeBgg(hot: int list, played: int list) =
    member val Requests: string list = [] with get, set

    member this.Download (url: string) (_: FetchPriority) =
        task {
            this.Requests <- this.Requests @ [ url.Substring(url.LastIndexOf '/' + 1) ]

            if url.Contains "/hot?" then
                return items hot
            elif url.Contains "/search?" then
                return items []
            elif url.Contains "/plays?id=" then
                return
                    XDocument.Parse
                        """<plays total="1"><play><players><player username="ann"/></players></play></plays>"""
            else
                let plays =
                    played
                    |> List.map (fun id ->
                        $"""<play><item objectid="{id}"><subtypes><subtype value="boardgame"/></subtypes></item></play>""")
                    |> String.concat ""

                return XDocument.Parse $"""<plays total="{played.Length}">{plays}</plays>"""
        }

    member this.Count(start: string) =
        this.Requests |> List.filter _.StartsWith(start) |> List.length

let private pickerFor (bgg: FakeBgg) =
    GameIdleProcessor((fun _ _ -> ()), (fun () -> 0), Unchecked.defaultof<IServiceProvider>, bgg.Download)

/// The scratch database with a play to start from, and no unfinished or outdated games, which would be picked first
let private openDatabase () =
    ScratchDatabase.connectionString.Value |> ignore
    let db = new DbContext()
    db.GetConnection().Execute("update Game set FetchAttempts = 99") |> ignore
    addGame db 7201 1
    db.GetConnection().Execute(
        "insert or replace into Play (Id, GameId, Length, PlayerCount) values (720100001, 7201, 60, 2)")
    |> ignore
    db

[<Fact>]
let ``the new games that a user played are all picked on the first try`` () =
    task {
        use db = openDatabase ()
        addGame db 7202 40
        let bgg = FakeBgg(hot = [ 7201 ], played = [ 7299; 7201; 7202; 7298 ])
        let! picked = pickerFor(bgg).Pick(db, CancellationToken.None)
        Assert.Equal<(int * FetchKind) list>([ 7298, Full; 7299, Full ], List.sort picked)
        // The game's total is in the database, and ann's plays fit on the page that shows how many there are
        Assert.Equal<string list>(
            [ "hot?type=boardgame"; "plays?id=7201&page=1"; "plays?username=ann&page=1" ],
            bgg.Requests |> List.map (fun r -> if r.StartsWith "plays?id=" then "plays?id=7201&page=1" else r))
    }

[<Fact>]
let ``after a few tries without a new game, a stale one they turned up is picked`` () =
    task {
        use db = openDatabase ()
        addGame db 7202 40
        let bgg = FakeBgg(hot = [ 7201 ], played = [ 7201; 7202 ])
        let! picked = pickerFor(bgg).Pick(db, CancellationToken.None)
        Assert.Equal<(int * FetchKind) list>([ 7202, Full ], picked)
        Assert.Equal(6, bgg.Count "plays?")
        Assert.Equal(0, bgg.Count "search?")
    }

[<Fact>]
let ``new hot games go before stale ones, and both before random games`` () =
    task {
        use db = openDatabase ()
        addGame db 7202 40
        let withNew = FakeBgg(hot = [ 7201; 7299; 7202; 7298 ], played = [ 7297 ])
        let! picked = pickerFor(withNew).Pick(db, CancellationToken.None)
        Assert.Equal<(int * FetchKind) list>([ 7299, Full; 7298, Full ], picked)

        let withStale = FakeBgg(hot = [ 7201; 7202 ], played = [ 7299 ])
        let! picked = pickerFor(withStale).Pick(db, CancellationToken.None)
        Assert.Equal<(int * FetchKind) list>([ 7202, Full ], picked)
        Assert.Equal(0, withStale.Count "plays?")
    }

[<Fact>]
let ``unfinished and outdated games go first, without asking BGG`` () =
    task {
        use db = openDatabase ()
        let set (sql: string) = db.GetConnection().Execute sql |> ignore
        let bgg = FakeBgg(hot = [ 7298 ], played = [])
        let picker = pickerFor bgg

        addGame db 7203 1
        set $"update Game set UpdateVersion = {Game.INFO_ONLY_UPGRADE_FROM} where Id = 7203"
        let! picked = picker.Pick(db, CancellationToken.None)
        Assert.Equal<(int * FetchKind) list>([ 7203, InfoOnly ], picked)

        // Games that only lack info share a request for it
        addGame db 7205 1
        set "update Game set UpdateVersion = 4 where Id = 7205"
        let! picked = picker.Pick(db, CancellationToken.None)
        Assert.Equal<(int * FetchKind) list>([ 7203, InfoOnly; 7205, InfoOnly ], picked)

        // Older ones need their plays too, so they're fetched one at a time
        set "update Game set UpdateVersion = 2 where Id = 7203"
        let! picked = picker.Pick(db, CancellationToken.None)
        Assert.Equal<(int * FetchKind) list>([ 7203, Full ], picked)

        addGame db 7204 1
        set "update Game set UpdateFinishedAt = null where Id = 7204"
        let! picked = picker.Pick(db, CancellationToken.None)
        Assert.Equal<(int * FetchKind) list>([ 7204, Full ], picked)

        Assert.Empty bgg.Requests
    }

[<Fact>]
let ``no more games are picked at once than share a request for their info`` () =
    task {
        use db = openDatabase ()
        let bgg = FakeBgg(hot = [ 7201 ], played = [ 7300..7399 ])
        let! picked = pickerFor(bgg).Pick(db, CancellationToken.None)
        Assert.Equal(20, picked |> List.distinct |> List.length)
    }

[<Fact>]
let ``the hot list is downloaded once for several picks, and games fetched since aren't picked again`` () =
    task {
        use db = openDatabase ()
        addGame db 7202 40
        let bgg = FakeBgg(hot = [ 7296; 7202 ], played = [ 7297 ])
        let picker = pickerFor bgg

        for expected in [ 7296; 7202; 7297 ] do
            let! picked = picker.Pick(db, CancellationToken.None)
            Assert.Equal<(int * FetchKind) list>([ expected, Full ], picked)
            addGame db expected 0

        Assert.Equal(1, bgg.Count "hot?")
    }
