namespace GameTime.Services.Internal

open System
open System.Collections.Generic
open System.Globalization
open System.Text

/// <summary>
/// Simplifies titles for searching, so that "orleans" finds "Orléans" and "heat pedal" finds "Heat: Pedal to the Metal".
///
/// .NET can split "é" into "e" and an accent itself, but only with the ICU library. Production does without ICU, and
/// there .NET leaves letters as they are without any error. So the letters are listed here instead.
///
/// ACCENTED comes from Unicode's data. The test in TitleFoldingTests works it out again, using ICU on the development
/// machine, and prints the list to paste here if it differs. To cover more characters, add to the test's ranges.
///
/// WITHOUT_BASE is the letters that Unicode doesn't split, so someone has to choose what people would type instead. The
/// choices are from ICU's "Latin-ASCII" conversion, whose source is Latin-ASCII.xml in Unicode's CLDR
/// (common/transforms). To see what it does with every such letter in the Latin blocks:
///
///     python3 -c 'import unicodedata as u
///     for c in map(chr, range(0xC0, 0x250)):
///         if u.category(c) == "Ll" and u.normalize("NFKD", c) == c: print(c)' > letters
///     uconv -f utf-8 -t utf-8 -x Latin-ASCII letters | paste letters -
///
/// uconv is in Debian's icu-devtools. Most of those letters are phonetic or historical. The ones here are the ones
/// that were in titles in December 2026 (ß æ ø ł ð þ ı), and others from the alphabets of living languages. ICU leaves
/// "ə" alone, so it isn't here. After changing this list, run the test, since ACCENTED depends on it ("ǿ" is "ø" with
/// an accent).
/// </summary>
module TitleFolding =
    /// Lowercase letters that Unicode doesn't split, and what to type for them
    let WITHOUT_BASE =
        [ 'ß', "ss"
          'æ', "ae"
          'œ', "oe"
          'ø', "o"
          'ł', "l"
          'đ', "d"
          'ð', "d"
          'þ', "th"
          'ı', "i"
          'ħ', "h"
          'ŋ', "n"
          'ŧ', "t" ]

    /// What's left without the accent or other styling, and the characters it stands for. Only characters that have no
    /// lowercase form, since the rest are made lowercase first.
    let ACCENTED =
        [ "0", "⁰₀０"
          "1", "¹₁１"
          "1 2", "½"
          "1 4", "¼"
          "2", "²₂２"
          "3", "³₃３"
          "3 4", "¾"
          "4", "⁴₄４"
          "5", "⁵₅５"
          "6", "⁶₆６"
          "7", "⁷₇７"
          "8", "⁸₈８"
          "9", "⁹₉９"
          "a", "ªàáâãäåāăąǎǟǡǻȁȃȧḁạảấầẩẫậắằẳẵặａ"
          "ae", "ǣǽ"
          "aʾ", "ẚ"
          "b", "ḃḅḇｂ"
          "c", "çćĉċčḉｃ"
          "d", "ďḋḍḏḑḓｄ"
          "dz", "ǆǳ"
          "e", "èéêëēĕėęěȅȇȩḕḗḙḛḝẹẻẽếềểễệｅ"
          "f", "ḟｆ"
          "ff", "ﬀ"
          "ffi", "ﬃ"
          "ffl", "ﬄ"
          "fi", "ﬁ"
          "fl", "ﬂ"
          "g", "ĝğġģǧǵḡｇ"
          "h", "ĥȟḣḥḧḩḫẖｈ"
          "i", "ìíîïĩīĭįİǐȉȋḭḯỉịｉ"
          "ij", "ĳ"
          "j", "ĵǰｊ"
          "k", "ķǩḱḳḵｋ"
          "l", "ĺļľŀḷḹḻḽｌ"
          "lj", "ǉ"
          "m", "ḿṁṃｍ"
          "n", "ñńņňŉǹṅṇṉṋｎ"
          "nj", "ǌ"
          "o", "ºòóôõöōŏőơǒǫǭǿȍȏȫȭȯȱṍṏṑṓọỏốồổỗộớờởỡợｏ"
          "p", "ṕṗｐ"
          "q", "ｑ"
          "r", "ŕŗřȑȓṙṛṝṟｒ"
          "s", "śŝşšſșṡṣṥṧṩẛｓ"
          "t", "ţťțṫṭṯṱẗｔ"
          "u", "ùúûüũūŭůűųưǔǖǘǚǜȕȗṳṵṷṹṻụủứừửữựｕ"
          "v", "ṽṿｖ"
          "w", "ŵẁẃẅẇẉẘｗ"
          "x", "ẋẍｘ"
          "y", "ýÿŷȳẏẙỳỵỷỹｙ"
          "z", "źżžẑẓẕｚ"
          "ʒ", "ǯ"
          "α", "ά"
          "β", "ϐ"
          "ε", "έϵ"
          "η", "ή"
          "θ", "ϑ"
          "ι", "ΐίϊ"
          "κ", "ϰ"
          "μ", "µ"
          "ο", "ό"
          "π", "ϖ"
          "ρ", "ϱ"
          "ς", "ϲ"
          "υ", "ΰϋύϒϓϔ"
          "φ", "ϕ"
          "ω", "ώ"
          "а", "ӑӓ"
          "г", "ѓ"
          "е", "ѐёӗ"
          "ж", "ӂӝ"
          "з", "ӟ"
          "и", "йѝӣӥ"
          "к", "ќ"
          "о", "ӧ"
          "у", "ўӯӱӳ"
          "ч", "ӵ"
          "ы", "ӹ"
          "э", "ӭ"
          "і", "ї"
          "ѵ", "ѷ"
          "ә", "ӛ"
          "ө", "ӫ" ]

    let private replacements =
        let table = Dictionary<char, string>()
        for letter, plain in WITHOUT_BASE do
            table.Add(letter, plain)
        for plain, letters in ACCENTED do
            for letter in letters do
                table.Add(letter, plain)
        table

    /// Accents that come after their letter as a separate character. Other scripts' marks are kept, since dropping them
    /// can change the letter: Japanese が would become か.
    let private isAccent (c: char) = c >= '\u0300' && c <= '\u036F'

    let private isApostrophe (c: char) = c = '\'' || c = '’' || c = '‘' || c = 'ʼ' || c = '´' || c = '`'

    let private isMark (c: char) =
        match Char.GetUnicodeCategory c with
        | UnicodeCategory.NonSpacingMark
        | UnicodeCategory.SpacingCombiningMark -> true
        | _ -> false

    /// Letters, digits, other scripts' marks, and halves of the characters that take two, such as rare Chinese ones
    let private isKept (c: char) = Char.IsLetterOrDigit c || Char.IsSurrogate c || Char.IsNumber c || isMark c

    /// <summary>
    /// the title in lowercase without accents or apostrophes, and with a single space for any other punctuation between
    /// words. Titles and searches both go through this, so it only has to be consistent, not readable. It's empty if
    /// there were no letters or digits.
    /// </summary>
    let fold (title: string) =
        let folded = StringBuilder(title.Length)

        for original in title do
            let c = Char.ToLowerInvariant original

            if Char.IsAsciiLetterOrDigit c then
                folded.Append c |> ignore
            elif isAccent c || isApostrophe c then
                ()
            else
                match replacements.TryGetValue c with
                | true, plain -> folded.Append plain |> ignore
                | false, _ when isKept c -> folded.Append c |> ignore
                | false, _ ->
                    if folded.Length > 0 && folded[folded.Length - 1] <> ' ' then
                        folded.Append ' ' |> ignore

        folded.ToString().TrimEnd()
