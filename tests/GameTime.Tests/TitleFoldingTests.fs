module GameTime.Tests.TitleFoldingTests

open System
open System.Globalization
open System.Text
open Xunit

open GameTime.Services.Internal

[<Theory>]
[<InlineData("Heat: Pedal to the Metal", "heat pedal to the metal")>]
[<InlineData("Orléans", "orleans")>]
[<InlineData("ORLE\u0301ANS", "orleans")>] // the accent as a separate character
[<InlineData("  Rock 'n’ Roll – 7 & 8!  ", "rock n roll 7 8")>]
[<InlineData("Die Straße, Łódź, Æon, Þing", "die strasse lodz aeon thing")>]
[<InlineData("İstanbul ıı", "istanbul ii")>]
[<InlineData("x² ２", "x2 2")>]
[<InlineData("Ёлка", "елка")>]
[<InlineData("ガイア", "ガイア")>] // not カイア
[<InlineData("ที่", "ที่")>] // vowels and tones are marks in Thai
[<InlineData("𠮷野家", "𠮷野家")>] // the first character takes two chars
[<InlineData("?!", "")>]
let ``titles are simplified for searching`` (title: string, expected: string) =
    Assert.Equal(expected, TitleFolding.fold title)

/// The characters that ACCENTED covers. Add to these to cover more.
let private ranges =
    [ '\u00A0', '\u024F' // Latin, with superscript digits and fractions
      '\u0370', '\u052F' // Greek and Cyrillic
      '\u1E00', '\u1EFF' // more Latin, including Vietnamese
      '\u2070', '\u2089' // superscript and subscript digits
      '\uFB00', '\uFB04' // joined letters, such as "ﬁ"
      '\uFF10', '\uFF5A' ] // full-width digits and letters

/// Works out ACCENTED from .NET's Unicode data. See TitleFolding for why it isn't done this way when searching.
let private derive () =
    let withoutBase = Map.ofList TitleFolding.WITHOUT_BASE

    let plainOf (c: char) =
        // KD splits off accents, and also turns styled characters such as "²" into plain ones
        (string c).Normalize NormalizationForm.FormKD
        |> String.collect (fun part ->
            let part = Char.ToLowerInvariant part

            if part >= '\u0300' && part <= '\u036F' || part = 'ʼ' then ""
            elif Char.IsLetterOrDigit part then withoutBase.TryFind part |> Option.defaultValue (string part)
            else " ") // the slash in "½"
        |> _.Trim()

    [ for first, last in ranges do
          for c in first..last do
              let isLetterOrNumber =
                  (Char.IsLetter c && Char.GetUnicodeCategory c <> UnicodeCategory.ModifierLetter) || Char.IsNumber c
              // "İ" is looked up as it is, since .NET doesn't make it lowercase
              let isLowercased = c <> 'İ' && Char.ToLowerInvariant c <> c

              if isLetterOrNumber && not isLowercased && not (withoutBase.ContainsKey c) then
                  let plain = plainOf c
                  if plain <> "" && plain <> string c then
                      plain, c ]
    |> List.groupBy fst
    |> List.map (fun (plain, cs) -> plain, cs |> List.map (snd >> string) |> String.concat "")
    |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))

[<Fact>]
let ``the accented letters match Unicode's data`` () =
    Assert.True("é".Normalize(NormalizationForm.FormD).Length = 2, "This test needs ICU, which .NET isn't using")

    let derived = derive ()
    let source = derived |> List.map (fun (plain, letters) -> $"          \"{plain}\", \"{letters}\"") |> String.concat "\n"
    Assert.True((derived = TitleFolding.ACCENTED), $"TitleFolding.ACCENTED should be:\n{source}")
