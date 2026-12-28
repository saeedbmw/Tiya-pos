using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.UIA3;
using TiyaPos;
using TiyaPos.Configuration;
using TiyaPos.Services;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "tiya-stage61-wpf-uia-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("TIYA_DB_PATH", Path.Combine(root, "smoke.db"));
        try
        {
            Trace("START | Stage61 WPF role automation");
            var application = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            application.InitializeComponent();
            var database = new PosDatabase();
            database.Initialize();
            var auth = new AuthService(database);
            SetAppProperty(nameof(App.Database), database);
            SetAppProperty(nameof(App.Auth), auth);
            SetAppProperty(nameof(App.Features), new FeatureProfile { DisplayName = "Stage61 WPF Smoke" });
            Trace("PASS | Isolated SQLite database and WPF application initialized");

            var manager = RunBootstrapLogin(auth);
            Pass(1, "Initial manager can be created and authenticated through the real WPF bootstrap dialog.");

            auth.CreateSeller(manager, "stage61seller", "Stage61 Seller", "Stage61Seller!2026");
            var sellerLogin = auth.Authenticate("stage61seller", "Stage61Seller!2026");
            if (sellerLogin.Status != LoginStatus.Success || sellerLogin.Session is null || sellerLogin.Session.IsManager)
                throw new InvalidOperationException("The newly created seller could not authenticate with the seller role.");
            Pass(3, "A manager-created seller account authenticates with the seller role.");

            SetAppProperty(nameof(App.CurrentUser), manager);
            RunMainWindowSmoke(application, "TIYA POS | مدیریت و فروش", window =>
            {
                RequireVisible(window, "InventoryButton");
                RequireVisible(window, "UserManagementButton");
                RequireVisible(window, "ReportsButton");
                RequireVisible(window, "StoreSettingsButton");
                RequireVisible(window, "BackupButton");
                RequireNamed(window, "انتخاب کالا");
                RequireNamed(window, "سبد خرید");
            });
            Pass(2, "Manager main sales window opens; inventory, users, reports, settings and backup controls are visible.");

            SetAppProperty(nameof(App.CurrentUser), sellerLogin.Session);
            RunMainWindowSmoke(application, "TIYA POS | فروشنده", window =>
            {
                RequireAbsent(window, "InventoryButton");
                RequireAbsent(window, "UserManagementButton");
                RequireAbsent(window, "ReportsButton");
                RequireAbsent(window, "StoreSettingsButton");
                RequireAbsent(window, "BackupButton");
                RequireNamed(window, "انتخاب کالا");
                RequireNamed(window, "سبد خرید");

                var visibleText = window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                    .Select(element => element.Name)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToArray();
                var forbidden = visibleText.FirstOrDefault(name =>
                    name.Contains("قیمت خرید", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("سود", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("زیان", StringComparison.OrdinalIgnoreCase));
                if (forbidden is not null)
                    throw new InvalidOperationException("Seller UI exposed a restricted financial label: " + forbidden);
            });
            Pass(4, "Seller main sales window opens while manager-only controls are hidden.");
            Pass(5, "Seller-visible WPF text contains no purchase-price, profit or loss labels.");

            Console.WriteLine("SUMMARY | 5/5 Stage61 WPF role and bootstrap checks passed.");
            Console.WriteLine("SCOPE | Real Windows UI Automation of bootstrap, manager sales shell, seller sales shell and role-based navigation. No printer or physical payment terminal connected.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL | Stage61 WPF interactive UI automation: " + ex);
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", null);
        }
    }

    private static UserSession RunBootstrapLogin(AuthService auth)
    {
        Trace("INFO | Opening initial manager bootstrap dialog");
        var login = new LoginWindow(auth) { ShowBootstrap = true };
        var closed = 0;
        login.Closed += (_, _) => Interlocked.Exchange(ref closed, 1);
        Exception? failure = null;
        var worker = Task.Run(() =>
        {
            try
            {
                using var automation = new UIA3Automation();
                var window = WaitForWindow(automation, "ورود به TIYA POS", TimeSpan.FromSeconds(20));
                var username = RequireDescendant(window, "UsernameBox");
                var displayName = RequireDescendant(window, "DisplayNameBox");
                var submit = RequireDescendant(window, "SubmitButton");
                if (!submit.IsEnabled) throw new InvalidOperationException("Bootstrap submit button is disabled.");
                username.AsTextBox().Text = "stage61manager";
                displayName.AsTextBox().Text = "Stage 61 UI Automation";
                const string testPassword = "Stage61!Automation#2026";
                foreach (var name in new[] { "PasswordBox", "ConfirmBox" })
                {
                    var box = login.Dispatcher.Invoke(() =>
                    {
                        var control = (System.Windows.Controls.PasswordBox)login.FindName(name);
                        control.Focus();
                        control.SelectAll();
                        Clipboard.SetText(testPassword);
                        return control;
                    });
                    Keyboard.TypeSimultaneously(
                        FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL,
                        FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_V);
                    var deadline = DateTime.UtcNow.AddSeconds(3);
                    while (login.Dispatcher.Invoke(() => box.Password.Length) != testPassword.Length && DateTime.UtcNow < deadline)
                        Thread.Sleep(50);
                    if (login.Dispatcher.Invoke(() => box.Password.Length) != testPassword.Length)
                        throw new InvalidOperationException(name + " did not receive the expected password length.");
                }
                login.Dispatcher.Invoke(Clipboard.Clear);
                Trace("INFO | Bootstrap fields populated; raising the real WPF button click event");
                // PasswordBox deliberately has no UIA ValuePattern. After UIA has
                // located and validated the real submit control, raise its routed
                // Click event on the owning dispatcher so the production handler runs
                // with the secure values still present.
                login.Dispatcher.Invoke(() =>
                {
                    var button = (System.Windows.Controls.Button)login.FindName("SubmitButton");
                    button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent, button));
                });

                var closeDeadline = DateTime.UtcNow.AddSeconds(12);
                while (Volatile.Read(ref closed) == 0 && DateTime.UtcNow < closeDeadline) Thread.Sleep(100);
                if (Volatile.Read(ref closed) == 0)
                {
                    var message = window.FindFirstDescendant(cf => cf.ByAutomationId("MessageText"))?.AsLabel().Text;
                    throw new InvalidOperationException("Bootstrap dialog remained open: " + (message ?? "no validation message"));
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                Console.Error.WriteLine("FAIL | Bootstrap UIA worker: " + ex);
                try { if (Volatile.Read(ref closed) == 0) login.Dispatcher.Invoke(new Action(login.Close), DispatcherPriority.Send); } catch { }
            }
        });

        var result = login.ShowDialog();
        if (!worker.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Bootstrap UIA worker did not finish.");
        if (failure is not null) throw new InvalidOperationException("Bootstrap UI Automation failed.", failure);
        if (result != true || login.AuthenticatedSession is null || !login.AuthenticatedSession.IsManager)
            throw new InvalidOperationException("Initial manager was not authenticated by the WPF bootstrap dialog.");
        Trace("PASS | Initial manager authenticated");
        return login.AuthenticatedSession;
    }

    private static void RunMainWindowSmoke(Application app, string expectedTitle, Action<AutomationElement> assertions)
    {
        Trace("INFO | Constructing MainWindow for " + expectedTitle);
        var window = new MainWindow();
        app.MainWindow = window;
        Exception? failure = null;
        var worker = Task.Run(() =>
        {
            try
            {
                using var automation = new UIA3Automation();
                var ui = WaitForWindow(automation, expectedTitle, TimeSpan.FromSeconds(20));
                assertions(ui);
                Trace("PASS | UIA assertions completed for " + expectedTitle);
            }
            catch (Exception ex)
            {
                failure = ex;
                Console.Error.WriteLine("FAIL | MainWindow UIA worker: " + ex);
            }
            finally { try { window.Dispatcher.Invoke(new Action(window.Close), DispatcherPriority.Send); } catch { } }
        });
        window.ShowDialog();
        if (!worker.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("MainWindow UIA worker did not finish for " + expectedTitle);
        if (failure is not null) throw new InvalidOperationException("MainWindow UI Automation failed for " + expectedTitle, failure);
    }

    private static AutomationElement WaitForWindow(UIA3Automation automation, string title, TimeSpan timeout)
    {
        var desktop = automation.GetDesktop();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var window = desktop.FindFirstChild(cf => cf.ByName(title));
            if (window is not null) return window;
            Thread.Sleep(200);
        }
        throw new TimeoutException("WPF window did not appear in UI Automation: " + title);
    }

    private static AutomationElement RequireDescendant(AutomationElement window, string automationId) =>
        window.FindFirstDescendant(cf => cf.ByAutomationId(automationId))
        ?? throw new InvalidOperationException("Required WPF control is missing from UI Automation: " + automationId);

    private static void RequireVisible(AutomationElement window, string automationId)
    {
        var element = RequireDescendant(window, automationId);
        if (element.IsOffscreen) throw new InvalidOperationException("Manager control is off-screen: " + automationId);
    }

    private static void RequireAbsent(AutomationElement window, string automationId)
    {
        if (window.FindFirstDescendant(cf => cf.ByAutomationId(automationId)) is not null)
            throw new InvalidOperationException("Seller can see manager-only control: " + automationId);
    }

    private static void RequireNamed(AutomationElement window, string name)
    {
        if (window.FindFirstDescendant(cf => cf.ByName(name)) is null)
            throw new InvalidOperationException("Expected sales UI element is missing: " + name);
    }

    private static void SetAppProperty(string name, object value)
    {
        var property = typeof(App).GetProperty(name, BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMemberException(typeof(App).FullName, name);
        property.SetValue(null, value);
    }

    private static void Pass(int number, string message) =>
        Console.WriteLine($"PASS {number}/5 | {message}");

    private static void Trace(string message)
    {
        Console.WriteLine(message);
        Console.Out.Flush();
    }
}