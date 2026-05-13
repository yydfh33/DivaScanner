namespace DivaScanner.WinForms;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        try
        {
            File.WriteAllText("startup.log", $"[{DateTime.Now}] Main() entered\n");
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
