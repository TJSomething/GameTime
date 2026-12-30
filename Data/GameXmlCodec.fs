/// <summary>
/// packs a game's BGG info, as the XML BGG sent, into a few hundred bytes with zstd. Most of each game's XML is the same
/// polls and statistics elements, so a dictionary of that shared text halves the size.
/// </summary>
module GameTime.Data.GameXmlCodec

open System.IO
open System.Reflection
open System.Text
open System.Xml
open System.Xml.Linq
open ZstdSharp

/// The dictionary new rows are packed with. To replace it, add the new file to GameTime.fsproj, insert it into
/// XmlDictionary in a migration, and raise this. Dictionaries that rows still use can never be changed or deleted.
let CURRENT_DICTIONARY = 1

/// The production server gets a small share of a CPU, and refetches pack every game. The highest level, 19, takes over 3
/// times as long to save a byte per game.
let private LEVEL = 15

/// The last dictionary packed with and its compressor. Preparing a dictionary takes several times as long as packing a
/// game, so it's kept. A compressor can't be used by two threads at once, so this is locked while packing.
let private compressorLock = obj ()
let mutable private lastCompressor: struct (byte array * Compressor) voption = ValueNone

/// <summary>
/// a dictionary that ships with the app, for the migration that stores it
/// </summary>
let bundledDictionary (id: int) =
    let name = $"GameXml{id}.zdict"
    use stream = Assembly.GetExecutingAssembly().GetManifestResourceStream name

    if isNull stream then
        failwith $"{name} isn't embedded in the app"

    use memory = new MemoryStream()
    stream.CopyTo memory
    memory.ToArray()

/// BGG's text can have characters XML doesn't allow, which XmlFetcher lets through as well
let private toXmlBytes (item: XElement) =
    // A copy, since the caller still reads the original. BGG pads its XML with a lot of whitespace.
    let copy = XElement item

    copy.DescendantNodes()
    |> Seq.choose (function
        | :? XText as text when System.String.IsNullOrWhiteSpace text.Value -> Some text
        | _ -> None)
    |> Seq.toList
    |> List.iter _.Remove()

    let settings =
        XmlWriterSettings(
            OmitXmlDeclaration = true,
            CheckCharacters = false,
            // Keeps carriage returns, which a reader would otherwise turn into line feeds
            NewLineHandling = NewLineHandling.Entitize,
            Encoding = UTF8Encoding(false))

    use memory = new MemoryStream()

    do
        use writer = XmlWriter.Create(memory, settings)
        copy.Save writer

    memory.ToArray()

/// <summary>
/// packs a game's item element, without the whitespace between elements
/// </summary>
/// <param name="dictionary">pass the same array each time, since a different one has to be prepared again</param>
let pack (dictionary: byte array) (item: XElement) : byte array =
    let bytes = toXmlBytes item

    lock compressorLock (fun () ->
        let compressor =
            match lastCompressor with
            | ValueSome(struct (last, compressor)) when obj.ReferenceEquals(last, dictionary) -> compressor
            | previous ->
                previous |> ValueOption.iter (fun struct (_, compressor) -> compressor.Dispose())
                lastCompressor <- ValueNone
                let compressor = new Compressor(LEVEL)
                compressor.LoadDictionary dictionary
                lastCompressor <- ValueSome(struct (dictionary, compressor))
                compressor

        compressor.Wrap(bytes).ToArray())

/// <summary>
/// the item element that pack was given
/// </summary>
/// <param name="dictionary">the dictionary it was packed with</param>
let unpack (dictionary: byte array) (data: byte array) : XElement =
    use decompressor = new Decompressor()
    decompressor.LoadDictionary dictionary
    use stream = new MemoryStream(decompressor.Unwrap(data).ToArray())
    use reader = XmlReader.Create(stream, XmlReaderSettings(CheckCharacters = false))
    XElement.Load reader
