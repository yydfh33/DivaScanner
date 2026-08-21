using System.Text;

namespace DivaScanner.WinForms;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        try
        {
            File.WriteAllText("startup.log", $"[{DateTime.Now}] Main() entered\n");
            // CpkArchive reads legacy code pages that .NET Core omits by default;
            // without this the base-game scan throws on every CPK.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            ApplicationConfiguration.Initialize();
            File.AppendAllText("startup.log", $"[{DateTime.Now}] Initialize() done\n");
            var form = new MainForm();
            File.AppendAllText("startup.log", $"[{DateTime.Now}] MainForm created\n");
            form.Shown += (_, _) => File.AppendAllText("startup.log", $"[{DateTime.Now}] Form Shown\n");
            Application.Run(form);
            File.AppendAllText("startup.log", $"[{DateTime.Now}] Application.Run exited\n");
        }
        catch (Exception ex)
        {
            File.AppendAllText("startup.log", $"[{DateTime.Now}] CRASH: {ex}\n");
        }
    }
}
