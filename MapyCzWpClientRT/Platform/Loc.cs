using System;
using Windows.ApplicationModel.Resources;
using Windows.System.UserProfile;
using Windows.UI.Xaml.Controls;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// This app's localization (br4-research/PHONE-LOCALIZATION-PLAN.md). Czech is the primary
    /// language and lives INLINE - as the literal in the XAML, or as this class's own
    /// czechDefault argument - so both stay readable; English comes from
    /// Strings/en/Resources.resw and is what every language OTHER than Czech/Slovak gets.
    ///
    /// **Why this is not just `x:Uid`**, which is the obvious mechanism and was the first attempt:
    /// MRM requires every named resource to have a DEFAULT-LANGUAGE candidate. With the Czech
    /// strings living in the XAML rather than in a cs resw, no key had one, and MakePRI said so
    /// explicitly -
    ///
    ///     MakePRI: warning 0xdef01051: No default or neutral resource given for
    ///     'Resources/MapView_SearchHint/Text'. The application may throw an exception for
    ///     certain user configurations when retrieving the resources.
    ///
    /// - which on a real device was a XamlParseException out of InitializeComponent the moment a
    /// page carrying an x:Uid was parsed. Shipping a cs resw too would satisfy MRM, but then every
    /// Czech string would exist in two places (XAML literal + resw) with the resw silently
    /// winning, which is the readability problem this design exists to avoid.
    ///
    /// So the language decision is made HERE, in C#, and MRM is consulted only when the answer is
    /// already "English":
    ///   - Czech (and Slovak - see DetectEnglish) never touches the resource system at all, so it
    ///     cannot throw and cannot be second-guessed by MRM scoring.
    ///   - Everything else looks up a key that genuinely has an English candidate, so the
    ///     retrieval is the safe case rather than the warned-about one.
    ///
    /// `GlobalizationPreferences.Languages`, NOT `ApplicationLanguages.Languages`: the latter is
    /// the user's preferences already filtered against the languages the PACKAGE ships, so on a
    /// Czech phone it would resolve to English (the only language with resources) and this gate
    /// would answer "English" for a Czech user - exactly backwards. GlobalizationPreferences is
    /// the raw, unfiltered system preference list.
    /// </summary>
    public static class Loc
    {
        /// <summary>Resolved once per app session. There is no in-app language picker (see the
        /// plan's Stage 5), so the answer cannot change while the app is running.</summary>
        private static readonly bool UseEnglish = DetectEnglish();

        private static readonly ResourceLoader Loader = CreateLoader();

        private static bool DetectEnglish()
        {
            try
            {
                // First of the user's RANKED preferences that this app has an opinion about wins;
                // anything it has NO opinion about falls through to English at the end. So a
                // German or Polish phone gets English rather than Czech - a reader of neither is
                // far likelier to manage English than Czech.
                //
                // SLOVAK DELIBERATELY GETS THE CZECH UI, not English: the two are mutually
                // intelligible to the point that Czech software is ordinary in Slovakia, and
                // mapy.cz itself ranks them that way - every API call in MapRender.Shared sends
                // lang: ["cs","sk","en"], i.e. sk grouped with cs ahead of en.
                //
                // Prefix match on purpose: "en" covers en-US/en-CA/en-AU/en-NZ/en-IN/... , "cs"
                // covers cs-CZ, "sk" covers sk-SK. The resources English then resolves against
                // live under the NEUTRAL Strings\en\ qualifier for the same reason, so every
                // English region is an exact language-level match rather than a region-fallback
                // guess.
                foreach (string tag in GlobalizationPreferences.Languages)
                {
                    if (tag.StartsWith("cs", StringComparison.OrdinalIgnoreCase) ||
                        tag.StartsWith("sk", StringComparison.OrdinalIgnoreCase)) return false;
                    if (tag.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return true;
                    // Any other language: keep scanning. Someone whose list is [de-DE, cs-CZ] has
                    // explicitly said they read Czech, so that second entry should still win.
                }
            }
            catch (Exception)
            {
                // A failed globalization query degrades to English - the same side as the default
                // below, and never takes the app down over it.
                return true;
            }
            return true;
        }

        private static ResourceLoader CreateLoader()
        {
            try
            {
                // GetForViewIndependentUse, NOT GetForCurrentView: map modules do real work on
                // background threads (PoiModule's block fetch, RouteModule's plan request), and
                // GetForCurrentView throws where there is no CoreWindow.
                return ResourceLoader.GetForViewIndependentUse();
            }
            catch (Exception)
            {
                return null; // every lookup below degrades to the inline Czech default
            }
        }

        /// <summary>Returns the English resource for <paramref name="key"/> when the UI is English
        /// and one exists, otherwise <paramref name="czechDefault"/> - the real Czech string,
        /// written inline at the call site so the code stays readable in the app's own language.</summary>
        public static string S(string key, string czechDefault)
        {
            if (!UseEnglish || Loader == null) return czechDefault;
            try
            {
                // Documented to return an EMPTY STRING (not null, not an exception) for a key it
                // cannot resolve - so "empty means fall back" is a real contract, not a guess.
                string translated = Loader.GetString(key);
                return string.IsNullOrEmpty(translated) ? czechDefault : translated;
            }
            catch (Exception)
            {
                return czechDefault;
            }
        }

        /// <summary>Czech needs THREE plural forms where English needs two (1 zastávku /
        /// 2-4 zastávky / 5+ zastávek), and .resw on this platform has no plural mechanism of its
        /// own - so the RULE, not just the noun, has to be per-language. Returns the noun only;
        /// callers compose the number themselves, since word order around it differs
        /// ("za 3 zastávky" vs "in 3 stops").</summary>
        public static string Plural(string key, int count, string czechOne, string czechFew, string czechMany)
        {
            if (UseEnglish)
            {
                string one = S(key + "_One", null);
                if (!string.IsNullOrEmpty(one))
                {
                    if (count == 1) return one;
                    return S(key + "_Many", one);
                }
            }

            if (count == 1) return czechOne;
            return count >= 2 && count <= 4 ? czechFew : czechMany;
        }

        /// <summary>XAML half of the same idea: the element keeps its Czech literal in the markup
        /// (readable, and what a Czech device actually shows, since this is then a no-op), and
        /// this overwrites it only when the UI is English AND a resource exists. Call it from the
        /// page/control constructor, after InitializeComponent.
        ///
        /// This replaces x:Uid - see the class doc comment for why that mechanism could not be
        /// used without duplicating every Czech string into a cs resw.</summary>
        public static void ApplyText(TextBlock target, string key)
        {
            if (target == null || !UseEnglish) return;
            string translated = S(key, null);
            if (!string.IsNullOrEmpty(translated)) target.Text = translated;
        }

        /// <summary>ApplyText's counterpart for anything content-bearing (Button, etc.).</summary>
        public static void ApplyContent(ContentControl target, string key)
        {
            if (target == null || !UseEnglish) return;
            string translated = S(key, null);
            if (!string.IsNullOrEmpty(translated)) target.Content = translated;
        }
    }
}
