using System.Text;

namespace DivaScanner.WinForms;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Written before anything else: if startup fails the main log may never
        // have been opened, and this is the only trace left.
        try { File.WriteAllText("startup.log", $"[{DateTime.Now}] Main() entered\n"); }
        catch { /* startup logging is best-effort */ }

        try
        {
            // Record session header with version, OS, and runtime info
            var version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown";
            var osVersion = Environment.OSVersion.VersionString;
            var runtimeVersion = Environment.Version.ToString();
            Log.Session($"DivaScanner {version} | OS: {osVersion} | Runtime: {runtimeVersion}");

            // CpkArchive reads legacy code pages that .NET Core omits by default;
            // without this the base-game scan throws on every CPK.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            ApplicationConfiguration.Initialize();
            var form = new MainForm();
            try { File.AppendAllText("startup.log", $"[{DateTime.Now}] MainForm constructed\n"); }
            catch { }

            Application.Run(form);
        }
        catch (Exception ex)
        {
            // Emergency fallback for crashes during initialization
            try { File.AppendAllText("startup.log", $"[{DateTime.Now}] CRASH: {ex}\n"); }
            catch { }
        }
    }
}
