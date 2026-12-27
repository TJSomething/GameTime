module GameTime.Tests.BggUserPlaysTests

open System.Xml.Linq
open Xunit

open GameTime.Services.Internal

let play (attrs: string) (players: string) =
    $"""<play id="1" date="2026-12-01" {attrs}><item name="Catan" objecttype="thing" objectid="13"/>{players}</play>"""

let two = """<players><player username="ann1" name="Ann"/><player username="bob1" name=""/><player username="" name=""/></players>"""
let good = play "quantity=\"1\" length=\"60\" incomplete=\"0\"" two

/// Fetches from these pages, and returns the result and how many were asked for
let fetch (pages: string list) =
    task {
        let mutable requests = 0
        let! result =
            BggUserPlays.fetch
                (fun url ->
                    requests <- requests + 1
                    Assert.EndsWith($"username=A%%20B&page={requests}", url)
                    task { return XDocument.Parse pages[requests - 1] })
                "A B"
        return result, requests
    }

let page (plays: string list) = $"""<plays username="A B" total="900">{String.concat "" plays}</plays>"""

[<Fact>]
let ``only finished single plays with a length and players are kept`` () =
    task {
        let! result, requests =
            fetch [
                page [
                    good
                    play "quantity=\"1\" length=\"0\" incomplete=\"0\"" two
                    play "quantity=\"3\" length=\"60\" incomplete=\"0\"" two
                    play "quantity=\"1\" length=\"60\" incomplete=\"1\"" two
                    play "quantity=\"1\" length=\"60\" incomplete=\"0\"" ""
                ]
            ]

        Assert.Equal(1, requests)
        Assert.Equal((true, 900, 5), (result.Found, result.Total, result.Read))
        let kept = Assert.Single(result.Plays)
        Assert.Equal((13, 3, 60, "2026-12-01"), (kept.GameId, kept.Players, kept.Minutes, kept.Date))
        Assert.Equal<string array>([| "Ann"; "bob1" |], kept.Names)
    }

[<Fact>]
let ``pages are read until there are enough plays, they run out, or the limit`` () =
    task {
        let untimed = play "length=\"0\"" two
        let half = page [ for i in 1..100 -> if i % 2 = 0 then good else untimed ]

        let! enough, enoughRequests = fetch [ half; half; half ]
        Assert.Equal((2, 100), (enoughRequests, enough.Plays.Length))

        let! _, untilEnd = fetch [ page (List.replicate 100 untimed); page [] ]
        Assert.Equal(2, untilEnd)

        let! limited, limitRequests = fetch (List.replicate 9 (page (List.replicate 100 untimed)))
        Assert.Equal((BggUserPlays.MAX_PAGES, 500), (limitRequests, limited.Read))
    }

[<Fact>]
let ``an unknown user isn't found, but one without plays is`` () =
    task {
        let! unknown, _ = fetch [ "<div class='messagebox error'>Invalid object or user</div>" ]
        Assert.False unknown.Found
        let! empty, _ = fetch [ page [] ]
        Assert.True empty.Found
    }
