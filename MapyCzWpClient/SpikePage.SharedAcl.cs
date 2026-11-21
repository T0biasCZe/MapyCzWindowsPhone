using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace MapyCzWpClient
{
    /// <summary>
    /// S9 - shared cache folder spike (br4-research/PHONE-SHARED-CACHE-PLAN.md). A WinRT (AppContainer) app cannot write to Public\Documents because the
    /// folder's DACL has no ACE for the AppContainer side of the token (NtCreateFile -> STATUS_ACCESS_DENIED). Idea: this interop-unlocked Silverlight
    /// app creates its OWN folder (so it owns it and may change its DACL), and gives "ALL APPLICATION PACKAGES" (S-1-15-2-1, in every AppContainer
    /// token) Full Control with an inheritable ACE. Then the WinRT app's Win32 calls on that folder should pass.
    /// The security APIs are reached by P/Invoke (needs ID_CAP_INTEROPSERVICES), trying advapi32.dll first and the API-set DLL second; every step logs
    /// which entry point answered or why none did. If P/Invoke is refused here, the same calls belong in a C++/CX component.
    /// </summary>
    public partial class SpikePage
    {
        private const string SharedDir = @"C:\Data\Users\Public\Documents\SharedCache";
        private const string AllAppPackagesDacl = "D:(A;OICI;FA;;;S-1-15-2-1)";
        private const int SeFileObject = 1;
        private const uint DaclSecurityInformation = 4, UnprotectedDacl = 0x20000000;

        private static class AclNative
        {
            // ConvertStringSecurityDescriptorToSecurityDescriptorW
            [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool ConvertSd_A(string sddl, uint revision, out IntPtr sd, out uint size);
            [DllImport("api-ms-win-security-sddl-l1-1-0.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool ConvertSd_B(string sddl, uint revision, out IntPtr sd, out uint size);

            // ConvertSecurityDescriptorToStringSecurityDescriptorW
            [DllImport("advapi32.dll", EntryPoint = "ConvertSecurityDescriptorToStringSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool SdToString_A(IntPtr sd, uint revision, uint info, out IntPtr str, out uint len);
            [DllImport("api-ms-win-security-sddl-l1-1-0.dll", EntryPoint = "ConvertSecurityDescriptorToStringSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool SdToString_B(IntPtr sd, uint revision, uint info, out IntPtr str, out uint len);

            // GetSecurityDescriptorDacl
            [DllImport("advapi32.dll", EntryPoint = "GetSecurityDescriptorDacl", SetLastError = true)]
            public static extern bool GetDacl_A(IntPtr sd, out bool present, out IntPtr dacl, out bool defaulted);
            [DllImport("api-ms-win-security-base-l1-1-0.dll", EntryPoint = "GetSecurityDescriptorDacl", SetLastError = true)]
            public static extern bool GetDacl_B(IntPtr sd, out bool present, out IntPtr dacl, out bool defaulted);

            // SetNamedSecurityInfoW / GetNamedSecurityInfoW
            [DllImport("advapi32.dll", EntryPoint = "SetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
            public static extern uint SetNamed_A(string name, int type, uint info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);
            [DllImport("api-ms-win-security-provider-l1-1-0.dll", EntryPoint = "SetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
            public static extern uint SetNamed_B(string name, int type, uint info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);
            [DllImport("advapi32.dll", EntryPoint = "GetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
            public static extern uint GetNamed_A(string name, int type, uint info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr sd);
            [DllImport("api-ms-win-security-provider-l1-1-0.dll", EntryPoint = "GetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
            public static extern uint GetNamed_B(string name, int type, uint info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr sd);
        }

        /// <summary>Runs the A variant, and if that DLL or export is missing, the B variant. Records which one answered in <paramref name="via"/>.</summary>
        private static T Either<T>(Func<T> a, Func<T> b, out string via)
        {
            try { T r = a(); via = "advapi32"; return r; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            T r2 = b();
            via = "api-set";
            return r2;
        }

        private void ReportMissing(string what, Exception ex)
        {
            Log("       " + what + ": " + ex.GetType().Name + " " + ex.Message);
        }

        private string ReadSddl(string path)
        {
            string via;
            IntPtr owner = IntPtr.Zero, group = IntPtr.Zero, dacl = IntPtr.Zero, sacl = IntPtr.Zero, sd = IntPtr.Zero;
            uint rc = Either(
                () => AclNative.GetNamed_A(path, SeFileObject, DaclSecurityInformation, out owner, out group, out dacl, out sacl, out sd),
                () => AclNative.GetNamed_B(path, SeFileObject, DaclSecurityInformation, out owner, out group, out dacl, out sacl, out sd),
                out via);
            if (rc != 0) return "GetNamedSecurityInfoW error " + rc;
            IntPtr str = IntPtr.Zero; uint len = 0;
            bool ok = Either(() => AclNative.SdToString_A(sd, 1, DaclSecurityInformation, out str, out len),
                             () => AclNative.SdToString_B(sd, 1, DaclSecurityInformation, out str, out len), out via);
            if (!ok) return "ConvertSecurityDescriptorToString error " + Marshal.GetLastWin32Error();
            return Marshal.PtrToStringUni(str);
        }

        private async Task S9_SharedAcl()
        {
            Log("S9 shared folder ACL: " + SharedDir);
            await Task.Yield();

            // 1. The folder, created by this app (so this app is its owner and may rewrite its DACL).
            try
            {
                Directory.CreateDirectory(SharedDir);
                Pass("S9.1 CreateDirectory", SharedDir);
            }
            catch (Exception ex) { Fail("S9.1 CreateDirectory", ex); return; }

            // 2. The DACL as it is now.
            try { Log("       DACL before: " + ReadSddl(SharedDir)); }
            catch (Exception ex) { ReportMissing("read DACL before (P/Invoke to the security APIs failed - needs ID_CAP_INTEROPSERVICES?)", ex); }

            // 3. Add the inheritable Full Control ACE for ALL APPLICATION PACKAGES.
            try
            {
                string via;
                IntPtr sd = IntPtr.Zero; uint size = 0;
                bool ok = Either(() => AclNative.ConvertSd_A(AllAppPackagesDacl, 1, out sd, out size),
                                 () => AclNative.ConvertSd_B(AllAppPackagesDacl, 1, out sd, out size), out via);
                if (!ok) throw new InvalidOperationException("ConvertStringSecurityDescriptor error " + Marshal.GetLastWin32Error());
                Log("       SDDL -> descriptor via " + via);

                bool present = false, defaulted = false; IntPtr dacl = IntPtr.Zero;
                ok = Either(() => AclNative.GetDacl_A(sd, out present, out dacl, out defaulted),
                            () => AclNative.GetDacl_B(sd, out present, out dacl, out defaulted), out via);
                if (!ok || !present || dacl == IntPtr.Zero) throw new InvalidOperationException("GetSecurityDescriptorDacl failed, error " + Marshal.GetLastWin32Error());

                string via2;
                uint rc = Either(() => AclNative.SetNamed_A(SharedDir, SeFileObject, DaclSecurityInformation | UnprotectedDacl, IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero),
                                 () => AclNative.SetNamed_B(SharedDir, SeFileObject, DaclSecurityInformation | UnprotectedDacl, IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero), out via2);
                if (rc != 0) throw new InvalidOperationException("SetNamedSecurityInfoW returned Win32 error " + rc + " (via " + via2 + "; 5 = access denied, 1314 = privilege not held)");
                Pass("S9.3 SetNamedSecurityInfoW", "ALL APPLICATION PACKAGES Full Control, inheritable (via " + via2 + ")");
            }
            catch (Exception ex) { Fail("S9.3 set DACL", ex); }

            // 4. The DACL after.
            try { Log("       DACL after:  " + ReadSddl(SharedDir)); }
            catch (Exception ex) { ReportMissing("read DACL after", ex); }

            // 5. Files made by this (Silverlight) side, for the WinRT app to find; created AFTER the ACE so they inherit it.
            try
            {
                string small = SharedDir + @"\shared_test.tmp";
                using (var fs = new FileStream(small, FileMode.Create, FileAccess.Write))
                {
                    byte[] ok = new byte[] { (byte)'o', (byte)'k' };
                    fs.Write(ok, 0, ok.Length);
                }
                var data = new byte[16 * 1024];
                new Random(5).NextBytes(data);
                string big = SharedDir + @"\shared_16k.tile";
                using (var fs = new FileStream(big, FileMode.Create, FileAccess.Write)) fs.Write(data, 0, data.Length);
                using (var fs = new FileStream(big, FileMode.Open, FileAccess.Read))
                {
                    var back = new byte[data.Length];
                    int n = fs.Read(back, 0, back.Length);
                    if (n != data.Length) throw new InvalidOperationException("read back " + n + " bytes");
                }
                Pass("S9.5 files written by Silverlight", "shared_test.tmp, shared_16k.tile");
            }
            catch (Exception ex) { Fail("S9.5 write files", ex); }

            Log("       NEXT: open the WinRT app > Nastaveni > Diagnostika > 'Win32 souborove I/O (test)'.");
            Log("       Look at the 'SharedCache' target and the 'read of SL-created file' lines.");
        }
    }
}
