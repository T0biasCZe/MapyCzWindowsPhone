using System;
using System.Collections.Generic;
using System.Text;

namespace Br4Decoder
{
    /// <summary>
    /// Port of DataLoader::Sources::BarrelV4::CLocalizedStringDecoder (func9451 / func9458)
    /// and the language-picking policy in MapControl::Localization::CLanguageSelector::Select
    /// (func4683).
    ///
    /// Attribute types 15 and 16 do NOT carry a plain string. They carry a VarUInt byte length
    /// followed by a *nested* blob, and that blob is its own little bitstream holding one or
    /// more translations. Decoding it as if it were text is what produced the long-standing
    /// "POI names have two junk leading characters" symptom: the junk was the first record's
    /// language word and the first translation's byte length, being rendered as text.
    ///
    /// Blob grammar (from func9451's two nested loops), repeated until the bitstream is
    /// exhausted:
    ///
    ///     group:
    ///       language record(s):    VarUInt w
    ///                              languageCode = w >> 2      (0 terminates the whole blob)
    ///                              isDefault    = (w >> 1) &amp; 1
    ///                              more         = w &amp; 1        (another language shares this text)
    ///                              repeat while `more`
    ///       VarUInt byteLength
    ///       byteLength bytes of UTF-8            (shared by every language in the group)
    ///
    /// func9451 asserts the stream is byte-aligned before the text bytes and then advances the
    /// position by byteLength*8 rather than reading bit-by-bit, which is why the text can be
    /// taken as a raw byte range.
    ///
    /// Verified against real POI tiles: every name attribute in
    /// hajveslezsku/z12/har_extracted/poi/online/v7/3/11-1124-693.br4 is the single word 34,
    /// i.e. languageCode 8 ("other" - the local/native name), isDefault set, no continuation,
    /// followed by the UTF-8 byte length. That byte length differs from the character count on
    /// the diacritic-bearing values ("Oční optika Visumed" is 19 chars / 21 bytes, and the word
    /// is 21), which is what makes this a confirmation rather than a coincidence.
    /// </summary>
    public sealed class LocalizedString
    {
        private readonly List<LocalizedTranslation> _translations = new List<LocalizedTranslation>();

        public IList<LocalizedTranslation> Translations { get { return _translations; } }

        /// <summary>Parses one localized-string blob (the bytes AFTER the outer VarUInt length).</summary>
        public static LocalizedString Parse(byte[] blob)
        {
            if (blob == null) throw new ArgumentNullException(nameof(blob));
            var result = new LocalizedString();
            if (blob.Length == 0) return result;

            var bs = new BitStream(blob);
            var group = new List<LocalizedTranslation>();
            while (bs.BitPosition < bs.BitLength)
            {
                group.Clear();
                bool more;
                do
                {
                    ulong word = bs.ReadVarUInt();
                    int code = (int)(word >> 2);
                    // func9451: a zero language code aborts the whole blob and yields the empty
                    // string - it is a terminator, not a translation with an unknown language.
                    if (code == 0) return result;
                    var t = new LocalizedTranslation();
                    t.LanguageCode = code;
                    t.IsDefault = ((word >> 1) & 1) != 0;
                    more = (word & 1) != 0;
                    group.Add(t);
                } while (more);

                ulong byteLength = bs.ReadVarUInt();
                if (byteLength > 10000000)
                    throw new Br4FormatException($"implausible localized-string length {byteLength} - likely desync");
                bs.AlignByte();
                byte[] bytes = bs.ReadBytes((int)byteLength);
                // Not Encoding.GetString(byte[]) - Silverlight only has the (byte[], int, int)
                // overload, and this file compiles into the WP8.1 target via MapRender.Shared.
                string text = Encoding.UTF8.GetString(bytes, 0, bytes.Length);
                for (int i = 0; i < group.Count; i++)
                {
                    group[i].Text = text;
                    result._translations.Add(group[i]);
                }
            }
            return result;
        }

        /// <summary>
        /// Port of CLanguageSelector::Select (func4683). Priority, highest first:
        ///   1. the application language - matched exactly, and returned immediately
        ///   2. the system language
        ///   3. "en"
        ///   4. the first translation flagged as the default
        ///   5. the first translation at all
        /// Returns null only when there are no translations.
        /// </summary>
        public string Select(string applicationLanguage, string systemLanguage)
        {
            if (_translations.Count == 0) return null;

            LocalizedTranslation systemMatch = null;
            LocalizedTranslation englishMatch = null;
            LocalizedTranslation defaultMatch = null;

            for (int i = 0; i < _translations.Count; i++)
            {
                var t = _translations[i];
                string tag = t.LanguageTag;
                if (!string.IsNullOrEmpty(applicationLanguage) && tag == applicationLanguage)
                    return t.Text; // strong match - func4683 returns without finishing the loop
                if (systemMatch == null && !string.IsNullOrEmpty(systemLanguage) && tag == systemLanguage)
                    systemMatch = t;
                if (englishMatch == null && tag == "en")
                    englishMatch = t;
                if (defaultMatch == null && t.IsDefault)
                    defaultMatch = t;
            }

            if (systemMatch != null) return systemMatch.Text;
            if (englishMatch != null) return englishMatch.Text;
            if (defaultMatch != null) return defaultMatch.Text;
            return _translations[0].Text;
        }

        public override string ToString()
        {
            return Select(null, null) ?? string.Empty;
        }
    }

    public sealed class LocalizedTranslation
    {
        /// <summary>Raw DataLoader::Sources::BarrelV4::ELanguageCode value.</summary>
        public int LanguageCode;
        /// <summary>Set on the translation the producer considers canonical for this feature.</summary>
        public bool IsDefault;
        public string Text;

        public string LanguageTag { get { return LanguageCodes.ToTag(LanguageCode); } }

        public override string ToString()
        {
            return LanguageTag + (IsDefault ? "*" : "") + "=\"" + Text + "\"";
        }
    }

    /// <summary>
    /// DataLoader::Sources::BarrelV4::ELanguageCode. Extracted from the enum-converter table
    /// built by func9462, where each entry writes its two-character tag as a packed little-endian
    /// u16 next to its numeric value. Two entries are not two characters: 0 is "none" (an inline
    /// u32) and 8 is "other" (five bytes pulled from .rodata) - 8 is the one that actually shows
    /// up in real POI data, and it means "the local/native name", not a spoken language.
    /// </summary>
    public static class LanguageCodes
    {
        private static readonly string[] Tags =
        {
            "none",  // 0
            "cs",    // 1
            "en",    // 2
            "de",    // 3
            "fr",    // 4
            "es",    // 5
            "pl",    // 6
            "ru",    // 7
            "other", // 8
            "nl",    // 9
            "el",    // 10
            "it",    // 11
            "pt",    // 12
            "sl",    // 13
            "tr",    // 14
            "bg",    // 15
            "da",    // 16
            "fi",    // 17
            "he",    // 18
            "hr",    // 19
            "hu",    // 20
            "no",    // 21
            "ro",    // 22
            "sk",    // 23
            "sr",    // 24
            "sv",    // 25
            "uk",    // 26
            "vi",    // 27
        };

        public static string ToTag(int languageCode)
        {
            if (languageCode >= 0 && languageCode < Tags.Length) return Tags[languageCode];
            return "lang" + languageCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
