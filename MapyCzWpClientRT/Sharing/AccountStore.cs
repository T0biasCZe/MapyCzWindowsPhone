using System;
using Windows.Security.Credentials;

namespace MapyCzWpClientRT.Sharing
{
    internal sealed class TokenSet
    {
        public string Access, Refresh;
        public long ExpiresMs;
        public string AccountName;
    }

    /// <summary>
    /// The Seznam OAuth tokens of the signed-in account. Access + refresh token go to the PasswordVault (encrypted, per app), the account name and expiry
    /// to SharingSettings. The password the user types is never stored. Shared (linked file) by the app and the background task.
    /// </summary>
    internal static class AccountStore
    {
        private const string Resource = "MapyCzWpClientRT.Seznam";

        public static bool HasAccount { get { return !string.IsNullOrEmpty(SharingSettings.AccountName) && Load() != null; } }

        public static TokenSet Load()
        {
            try
            {
                var vault = new PasswordVault();
                string access = null, refresh = null;
                foreach (PasswordCredential c in vault.FindAllByResource(Resource))
                {
                    c.RetrievePassword();
                    if (c.UserName == "access") access = c.Password;
                    else if (c.UserName == "refresh") refresh = c.Password;
                }
                if (string.IsNullOrEmpty(refresh)) return null;
                return new TokenSet { Access = access ?? "", Refresh = refresh, ExpiresMs = SharingSettings.TokenExpiryMs, AccountName = SharingSettings.AccountName };
            }
            catch (Exception)
            {
                return null; // FindAllByResource throws when nothing is stored
            }
        }

        public static void Save(TokenSet t)
        {
            try
            {
                var vault = new PasswordVault();
                RemoveAll(vault);
                vault.Add(new PasswordCredential(Resource, "access", t.Access ?? ""));
                vault.Add(new PasswordCredential(Resource, "refresh", t.Refresh ?? ""));
                SharingSettings.TokenExpiryMs = t.ExpiresMs;
                if (!string.IsNullOrEmpty(t.AccountName)) SharingSettings.AccountName = t.AccountName;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[Sharing] AccountStore.Save failed: " + ex.Message);
            }
        }

        public static void Clear()
        {
            try { RemoveAll(new PasswordVault()); } catch (Exception) { }
            SharingSettings.AccountName = "";
            SharingSettings.TokenExpiryMs = 0;
        }

        private static void RemoveAll(PasswordVault vault)
        {
            try
            {
                foreach (PasswordCredential c in vault.FindAllByResource(Resource)) vault.Remove(c);
            }
            catch (Exception) { }
        }
    }
}
