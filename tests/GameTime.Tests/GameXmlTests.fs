[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.GameXmlTests

open System
open System.IO
open System.Xml
open System.Xml.Linq
open Dapper
open Xunit

open GameTime.Data

/// Reads XML the way XmlFetcher does
let private parse (xml: string) =
    use reader = XmlReader.Create(new StringReader(xml), XmlReaderSettings(CheckCharacters = false))
    XElement.Load reader

/// With BGG's padding, and characters that are easy to lose: a carriage return, a control character, and an emoji
let private item =
    parse
        "<item type=\"boardgame\" id=\"8201\">\n\t\t\t<name type=\"primary\" value=\"Café &amp; &quot;Ünïcode&quot; 地図 🎲\" />\n\t
            <description>First line&#13;&#10;Second &lt;b&gt; &#2;line\n\n  indented </description>\n\t\t
            <poll name=\"suggested_numplayers\"><results numplayers=\"4+\">\n<result value=\"Best\" numvotes=\"5\" /></results></poll>
            <empty /></item>"

let private store (db: DbContext) (gameId: int) (item: XElement) =
    task {
        use txn = db.GetConnection().BeginTransaction()
        do! GameXml.replace db txn gameId item
        txn.Commit()
    }

[<Fact>]
let ``a game's XML reads back as BGG sent it, without the padding`` () =
    task {
        ScratchDatabase.connectionString.Value |> ignore
        use db = new DbContext()
        let before = XElement item
        let started = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        do! store db 8201 item

        let! fetchedAt, storedAs =
            db.GetConnection().QuerySingleAsync<struct (int64 * string)>(
                "select FetchedAt, typeof(FetchedAt) from GameXml where GameId = 8201")

        Assert.Equal("integer", storedAs)
        Assert.InRange(fetchedAt, started, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        Assert.True(XNode.DeepEquals(before, item), "storing it changed the original")

        let! stored = GameXml.tryGet db 8201
        let stored = stored.Value

        let values (e: XElement) =
            [ for d in e.DescendantsAndSelf() do
                  yield d.Name.LocalName
                  yield! [ for a in d.Attributes() -> $"{a.Name}={a.Value}" ] ]

        Assert.Equal<string list>(values item, values stored)
        let description (e: XElement) = e.Element("description").Value
        Assert.Equal("First line\r\nSecond <b> \u0002line\n\n  indented ", description stored)
        Assert.Equal(description item, description stored)
        Assert.Equal(0, stored.Nodes() |> Seq.filter (fun n -> n :? XText) |> Seq.length)
    }

[<Fact>]
let ``a refetch replaces a game's XML, and deletes it when BGG no longer returns the game`` () =
    task {
        ScratchDatabase.connectionString.Value |> ignore
        use db = new DbContext()
        do! store db 8202 item
        do! store db 8202 (parse "<item id=\"8202\" />")
        let! stored = GameXml.tryGet db 8202
        Assert.Equal("<item id=\"8202\" />", string stored.Value)

        do! store db 8202 null
        let! stored = GameXml.tryGet db 8202
        Assert.True stored.IsNone
    }

[<Fact>]
let ``the stored dictionary is the bundled one, which is a zstd dictionary`` () =
    task {
        ScratchDatabase.connectionString.Value |> ignore
        use db = new DbContext()
        let id = GameXmlCodec.CURRENT_DICTIONARY

        let! stored =
            db.GetConnection().QuerySingleAsync<byte array>("select Data from XmlDictionary where Id = @Id", {| Id = id |})

        Assert.Equal<byte array>(GameXmlCodec.bundledDictionary id, stored)
        Assert.Equal<byte array>([| 0x37uy; 0xA4uy; 0x30uy; 0xECuy |], stored[..3])
    }

[<Fact>]
let ``packing on several threads, with more than one copy of the dictionary, keeps every game's XML`` () =
    let dictionaries = [| for _ in 1..2 -> GameXmlCodec.bundledDictionary GameXmlCodec.CURRENT_DICTIONARY |]

    let results =
        Array.Parallel.init 200 (fun i ->
            let item = XElement(XName.Get "item", XAttribute(XName.Get "id", i), String('x', i))
            let dictionary = dictionaries[i / 50 % 2]
            string item, string (GameXmlCodec.unpack dictionary (GameXmlCodec.pack dictionary item)))

    for expected, actual in results do
        Assert.Equal(expected, actual)
