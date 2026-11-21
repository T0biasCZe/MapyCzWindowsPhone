using System;
using System.Threading.Tasks;
using Windows.UI;
using Windows.UI.Popups;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Sharing;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>Settings > Účet: Seznam sign-in, "Find phone" on/off, interval, status. Logic in Core/SharingService.cs; this is only the UI.</summary>
    public sealed partial class SettingsPage
    {
        private Panel _accountPanel;
        private TextBlock _accountState, _shareStatus;
        private Button _accountButton, _shareNowButton;
        private ToggleSwitch _shareToggle, _foregroundToggle;
        private RadioButton[] _intervalOptions;
        private bool _syncingAccount, _accountBusy;

        /// <summary>Called from ScalePanel_Loaded for the panel that holds the account section (found by its AccountStateText).</summary>
        private void HookAccountPanel(Panel panel)
        {
            if (_accountPanel == panel) { RefreshAccountUi(); return; }   // Loaded fires again when the hub scrolls the section back in
            _accountPanel = panel;
            _accountState = (TextBlock)panel.FindName("AccountStateText");
            _shareStatus = (TextBlock)panel.FindName("ShareStatusText");
            _accountButton = (Button)panel.FindName("AccountButton");
            _shareNowButton = (Button)panel.FindName("ShareNowButton");
            _shareToggle = (ToggleSwitch)panel.FindName("ShareToggle");
            _foregroundToggle = (ToggleSwitch)panel.FindName("ForegroundToggle");
            _intervalOptions = new[]
            {
                (RadioButton)panel.FindName("Interval30Option"), (RadioButton)panel.FindName("Interval60Option"),
                (RadioButton)panel.FindName("Interval120Option"), (RadioButton)panel.FindName("Interval240Option"),
            };

            // localization (Czech inline, English from the resw)
            SetText(panel, "AccountHeading", "Share_AccountHeading", "Účet Seznam");
            SetText(panel, "ShareHintText", "Share_Hint", "Poloha se odesílá na Mapy.com k vašemu účtu: uvidíte telefon na mapy.com a v aplikaci a lidé, kterým pošlete odkaz, uvidí vaši polohu.");
            SetText(panel, "IntervalHeading", "Share_IntervalHeading", "Jak často na pozadí");
            SetText(panel, "IntervalHintText", "Share_IntervalHint", "Telefon spouští úlohu na pozadí nejčastěji jednou za 30 minut.");
            SetText(panel, "ForegroundHintText", "Share_ForegroundHint", "Když je mapa otevřená a má GPS, odešle se poloha nejvýš jednou za 2 minuty.");
            SetText(panel, "ShareStatusHeading", "Share_StatusHeading", "Stav");
            SetText(panel, "SharePrivacyText", "Share_Privacy", "Odesílá se: poloha, přesnost, směr, stav baterie a název telefonu. Heslo se do aplikace neukládá, jen přihlašovací tokeny (v zabezpečeném úložišti Windows Phone). Sdílení lze kdykoli vypnout; odhlášením se přestane odesílat.");
            _shareToggle.Header = Loc.S("Share_Toggle", "Sdílet polohu tohoto telefonu (Najít telefon)");
            _foregroundToggle.Header = Loc.S("Share_ForegroundToggle", "Častěji, když je aplikace otevřená");
            _shareNowButton.Content = Loc.S("Share_SendNow", "Odeslat polohu teď");
            _intervalOptions[0].Content = Loc.S("Share_Interval30", "30 minut");
            _intervalOptions[1].Content = Loc.S("Share_Interval60", "1 hodina");
            _intervalOptions[2].Content = Loc.S("Share_Interval120", "2 hodiny");
            _intervalOptions[3].Content = Loc.S("Share_Interval240", "4 hodiny");

            _accountButton.Click += AccountButton_Click;
            _shareNowButton.Click += ShareNowButton_Click;
            _shareToggle.Toggled += ShareToggle_Toggled;
            _foregroundToggle.Toggled += ForegroundToggle_Toggled;
            foreach (RadioButton r in _intervalOptions) r.Checked += IntervalOption_Checked;

            RefreshAccountUi();
        }

        private static void SetText(Panel panel, string name, string key, string czech)
        {
            var t = panel.FindName(name) as TextBlock;
            if (t != null) t.Text = Loc.S(key, czech);
        }

        private void RefreshAccountUi()
        {
            if (_accountState == null) return;
            _syncingAccount = true;
            try
            {
                bool signedIn = SharingService.SignedIn;
                _accountState.Text = signedIn
                    ? Loc.S("Share_SignedInAs", "Přihlášen jako") + " " + SharingService.AccountName
                    : Loc.S("Share_NotSignedIn", "Nepřihlášen. Přihlaste se účtem Seznam (stejným jako na mapy.cz).");
                _accountButton.Content = signedIn ? Loc.S("Share_SignOut", "Odhlásit") : Loc.S("Share_SignIn", "Přihlásit");
                _shareToggle.IsOn = signedIn && SharingSettings.Enabled;
                _foregroundToggle.IsOn = SharingSettings.ForegroundUpload;
                int minutes = SharingSettings.IntervalMinutes;
                foreach (RadioButton r in _intervalOptions) r.IsChecked = (string)r.Tag == minutes.ToString();
            }
            finally { _syncingAccount = false; }

            var status = new System.Text.StringBuilder();
            DateTimeOffset? last = SharingSettings.LastUpload;
            status.Append(Loc.S("Share_LastUpload", "Poslední odeslání") + ": " + (last.HasValue ? SharingService.AgoText(last.Value) : Loc.S("Share_Never", "zatím nikdy")));
            if (SharingSettings.Enabled && SharingSettings.Paused) status.Append("\n" + Loc.S("Share_Paused", "Odesílání je dočasně pozastavené (Moje Mapy > Sdílení polohy)."));
            string result = SharingSettings.LastUploadResult;
            if (!string.IsNullOrEmpty(result)) status.Append("\n" + Loc.S("Share_LastResult", "Výsledek") + ": " + result);
            status.Append("\n" + Loc.S("Share_Background", "Úloha na pozadí") + ": " +
                          (SharingBackgroundTask.IsRegistered
                              ? Loc.S("Share_BgOn", "zapnutá, každých") + " " + SharingSettings.IntervalMinutes + " min"
                              : Loc.S("Share_BgOff", "vypnutá")));
            _shareStatus.Text = status.ToString();
        }

        // ----- sign in / out -----

        private async void AccountButton_Click(object sender, RoutedEventArgs e)
        {
            if (_accountBusy) return;
            _accountBusy = true;
            try
            {
                if (SharingService.SignedIn)
                {
                    var confirm = new MessageDialog(
                        Loc.S("Share_SignOutQuestion", "Odhlásit účet? Sdílení polohy se zastaví a vaše aktivní sdílení se zruší."),
                        Loc.S("Share_SignOut", "Odhlásit"));
                    bool yes = false;
                    confirm.Commands.Add(new UICommand(Loc.S("Share_SignOut", "Odhlásit"), c => yes = true));
                    confirm.Commands.Add(new UICommand(Loc.S("Common_Cancel", "Zrušit")));
                    await confirm.ShowAsync();
                    if (yes) await SharingService.SignOutAsync();
                }
                else await ShowSignInDialogAsync();
            }
            finally { _accountBusy = false; }
            RefreshAccountUi();
        }

        private async Task ShowSignInDialogAsync()
        {
            var email = new TextBox { InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.EmailSmtpAddress } } }, PlaceholderText = "E-mail" };
            var password = new PasswordBox { PlaceholderText = Loc.S("Share_Password", "Heslo"), Margin = new Thickness(0, 8, 0, 0) };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 107, 74)), Margin = new Thickness(0, 12, 0, 0), FontSize = 14, Visibility = Visibility.Collapsed };
            var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Opacity = 0.7, Margin = new Thickness(0, 12, 0, 0),
                                       Text = Loc.S("Share_SignInHint", "Použijte klidně samostatný účet jen pro tuto aplikaci. Heslo se neukládá.") };
            var panel = new StackPanel();
            panel.Children.Add(email);
            panel.Children.Add(password);
            panel.Children.Add(error);
            panel.Children.Add(hint);

            var dialog = new ContentDialog
            {
                Title = Loc.S("Share_SignInTitle", "Přihlášení Seznam"),
                Content = panel,
                PrimaryButtonText = Loc.S("Share_SignIn", "Přihlásit"),
                SecondaryButtonText = Loc.S("Common_Cancel", "Zrušit"),
            };
            dialog.PrimaryButtonClick += async (s, args) =>
            {
                ContentDialogButtonClickDeferral deferral = args.GetDeferral();
                args.Cancel = true;                       // stay open unless it worked
                if (string.IsNullOrWhiteSpace(email.Text) || password.Password.Length == 0)
                {
                    ShowError(error, Loc.S("Share_FillBoth", "Vyplňte e-mail i heslo."));
                    deferral.Complete();
                    return;
                }
                dialog.IsPrimaryButtonEnabled = false;
                error.Visibility = Visibility.Collapsed;
                hint.Text = Loc.S("Share_SigningIn", "Přihlašuji…");
                string failure = null;
                try { failure = await SharingService.SignInAsync(email.Text, password.Password); }
                catch (Exception ex) { failure = "network|" + ex.GetType().Name + ": " + ex.Message; }
                dialog.IsPrimaryButtonEnabled = true;
                hint.Text = Loc.S("Share_SignInHint", "Použijte klidně samostatný účet jen pro tuto aplikaci. Heslo se neukládá.");
                if (failure == null) { args.Cancel = false; password.Password = ""; }
                else ShowError(error, DescribeLoginFailure(failure));
                deferral.Complete();
            };
            await dialog.ShowAsync();
        }

        private static void ShowError(TextBlock box, string text)
        {
            box.Text = text;
            box.Visibility = Visibility.Visible;
        }

        private static string DescribeLoginFailure(string failure)
        {
            int bar = failure.IndexOf('|');
            string kind = bar > 0 ? failure.Substring(0, bar) : failure;
            string detail = bar > 0 ? failure.Substring(bar + 1) : "";
            string text;
            switch (kind)
            {
                case "bad-credentials": text = Loc.S("Share_ErrBad", "Nesprávný e-mail nebo heslo."); break;
                case "unsupported": text = Loc.S("Share_ErrUnsupported", "Tento účet se z aplikace přihlásit nedá (např. dvoufázové ověření nebo nutná změna hesla). Přihlaste se jednou na mapy.cz v prohlížeči."); break;
                case "network": text = Loc.S("Share_ErrNetwork", "Nepodařilo se spojit se serverem Seznam."); break;
                default: text = Loc.S("Share_ErrServer", "Server Seznam přihlášení odmítl."); break;
            }
            return string.IsNullOrEmpty(detail) ? text : text + "\n(" + detail + ")";
        }

        // ----- sharing on / off, settings -----

        private async void ShareToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingAccount) return;
            if (_shareToggle.IsOn)
            {
                if (!SharingService.SignedIn)
                {
                    await new MessageDialog(Loc.S("Share_NeedSignIn", "Nejdřív se přihlaste účtem Seznam."), Loc.S("Share_Toggle", "Sdílet polohu tohoto telefonu (Najít telefon)")).ShowAsync();
                    RefreshAccountUi();
                    return;
                }
                var consent = new MessageDialog(
                    Loc.S("Share_Consent", "Telefon bude odesílat svou polohu na servery Mapy.com (Seznam.cz) k účtu {0}: v aplikaci i na pozadí. Uvidíte ho na mapy.com a uvidí ho lidé, kterým pošlete odkaz na sdílení. Pokračovat?").Replace("{0}", SharingService.AccountName),
                    Loc.S("Share_ConsentTitle", "Sdílení polohy"));
                bool yes = false;
                consent.Commands.Add(new UICommand(Loc.S("Share_ConsentYes", "Zapnout"), c => yes = true));
                consent.Commands.Add(new UICommand(Loc.S("Common_Cancel", "Zrušit")));
                await consent.ShowAsync();
                if (!yes) { RefreshAccountUi(); return; }

                string problem = await SharingService.EnableAsync();
                if (problem != null)
                    await new MessageDialog(Loc.S("Share_BgDenied", "Úloha na pozadí se nezaregistrovala") + ": " + problem + "\n" +
                                            Loc.S("Share_BgDeniedHint", "Poloha se bude odesílat jen při otevřené aplikaci. Povolte aplikaci běh na pozadí v nastavení telefonu (Úspora baterie)."),
                                            Loc.S("Share_ConsentTitle", "Sdílení polohy")).ShowAsync();
                _shareStatus.Text = Loc.S("Share_Sending", "Odesílám…");
                string r = await SharingService.UploadNowAsync();
                System.Diagnostics.Debug.WriteLine("[SHARE] first upload: " + r);
            }
            else
            {
                await SharingService.DisableAsync();
            }
            RefreshAccountUi();
        }

        private void ForegroundToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingAccount) return;
            SharingSettings.ForegroundUpload = _foregroundToggle.IsOn;
        }

        private async void IntervalOption_Checked(object sender, RoutedEventArgs e)
        {
            if (_syncingAccount) return;
            int minutes;
            if (!int.TryParse((string)((RadioButton)sender).Tag, out minutes)) return;
            SharingSettings.IntervalMinutes = minutes;
            if (SharingSettings.Enabled) await SharingService.RegisterBackgroundAsync();
            RefreshAccountUi();
        }

        private async void ShareNowButton_Click(object sender, RoutedEventArgs e)
        {
            if (!SharingSettings.Enabled)
            {
                await new MessageDialog(Loc.S("Share_NeedEnable", "Nejdřív zapněte sdílení polohy."), Loc.S("Share_ConsentTitle", "Sdílení polohy")).ShowAsync();
                return;
            }
            _shareNowButton.IsEnabled = false;
            _shareStatus.Text = Loc.S("Share_Sending", "Odesílám…");
            string r = await SharingService.UploadNowAsync();
            System.Diagnostics.Debug.WriteLine("[SHARE] upload now: " + r);
            _shareNowButton.IsEnabled = true;
            SharingService.RaiseChanged();
            RefreshAccountUi();
        }
    }
}
