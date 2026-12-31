open System
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.RegularExpressions
open System.Xml
open System.Xml.Linq

// This should mimic how the app fetches things. It also cleans up the XML so
// it's a bit easier to read.
let fetch (token: string) (url: string) (shouldFormat: bool) =
    // These can go into class members
    let xmlSettings = XmlReaderSettings(CheckCharacters = false, IgnoreWhitespace = shouldFormat)
    let client =
        let c = new HttpClient()
        c.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", token)
        c

    task {
        let! response = client.GetAsync(url)
        let! rawXmlString = response.Content.ReadAsStringAsync()
        let replacedXmlString = Regex.Replace(rawXmlString, @"[\x00-\x08\x0B\x0C\x0E-\x1F\uFFFE\uFFFF]", "")
        use xmlStream = new StringReader(replacedXmlString)
        use xmlReader = XmlReader.Create(xmlStream, xmlSettings)
        let doc =
            try
                XDocument.Load(xmlReader)
            with
            | ex ->
                printfn "Response:\n%O" response
                printfn "Body:"
                printfn "%s" replacedXmlString
                printfn "ERROR: %s" (ex.Message)
                raise ex
        return doc
    }

let bggToken = Environment.GetEnvironmentVariable("BGG_TOKEN")

let help () =
    printfn "Try something like:"
    printfn "BGG_TOKEN=\"$(jq -r '.BggBackendToken' settings.json)\" dotnet fsi scripts/TestFetch.fsx --format 'https://boardgamegeek.com/xmlapi2/thing?id=464134&stats=1'"
    exit 1

if bggToken = null || fsi.CommandLineArgs.Length = 0 then
    help()

let url, format =
    try
        let u = fsi.CommandLineArgs |> Array.tryFind (fun s -> s.StartsWith("https")) |> Option.defaultWith (fun () -> raise (Exception("needs a URL")))
        let f = fsi.CommandLineArgs |> Array.contains "--format"
        (u, f)
    with
        | ex ->
            printfn $"{ex}\n"
            help()

let doc = (fetch bggToken url format).Result

if format then
    let settings = XmlWriterSettings(
        Indent = true,
        IndentChars = "  ", // 2 spaces (matches xmllint default)
        NewLineChars = "\n",
        OmitXmlDeclaration = false
    )

    let sb = StringBuilder()
    use writer = XmlWriter.Create(sb, settings)
    doc.Save(writer)
    writer.Flush()
    printfn $"{sb.ToString()}"
else
    printfn $"{doc.ToString()}"
