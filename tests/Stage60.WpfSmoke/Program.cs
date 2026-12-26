using System.IO;
using System.Windows;
using System.Windows.Media;
using TiyaPos;
using TiyaPos.Services;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "tiya-wpf-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("TIYA_DB_PATH", Path.Combine(root, "smoke.db"));

        try
        {
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var database = new PosDatabase();
            database.Initialize();

            var login = new LoginWindow(new AuthService(database)) { ShowBootstrap = true };
            login.ApplyTemplate();
            login.Measure(new Size(1280, 900));
            login.Arrange(new Rect(0, 0, 1280, 900));
            login.UpdateLayout();

            var controlCount = CountVisualDescendants(login);
            if (login.Content is null || controlCount < 5 || login.DesiredSize.Width <= 0 || login.DesiredSize.Height <= 0)
                throw new InvalidOperationException($"WPF LoginWindow layout smoke failed. Controls={controlCount}, DesiredSize={login.DesiredSize}");

            login.Close();
            application.Shutdown();
            Console.WriteLine($"PASS | WPF LoginWindow constructed and laid out on STA thread; visual descendants={controlCount}; desired size={login.DesiredSize}");
            Console.WriteLine("SCOPE | Window object creation and WPF layout only; no interactive desktop rendering or mouse/keyboard automation was performed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL | WPF window smoke: " + ex);
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", null);
        }
    }

    private static int CountVisualDescendants(DependencyObject parent)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            count += CountVisualDescendants(VisualTreeHelper.GetChild(parent, i));
        return count;
    }
}
