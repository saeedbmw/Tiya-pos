using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using FlaUI.Core.Input;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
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
            var database = new PosDatabase();
            database.Initialize();
            var auth = new AuthService(database);
            SetAppProperty(nameof(App.Database), database);
            SetAppProperty(nameof(App.Auth), auth);
            SetAppProperty(nameof(App.Features), new FeatureProfile { DisplayName = "Stage61 WPF Smoke" });
            Trace("PASS | Isolated SQLite database and WPF application initialized");

            var manager = RunBootstrapLogin(auth);
            // Match the proven Stage60 bootstrap environment: load application resources
            // only after the modal login has completed, before constructing MainWindow.
            application.InitializeComponent();
            Pass(1, "Initial manager can be created and authenticated through the real WPF bootstrap dialog.");

            auth.CreateSeller(manager, "stage61seller", "Stage61 Seller", "Stage61Seller!2026");
            var sellerLogin = auth.Authenticate("stage61seller", "Stage61Seller!2026");
            if (sellerLogin.Status != LoginStatus.Success || sellerLogin.Session is null || sellerLogin.Session.IsManager)
                throw new InvalidOperationException("The newly created seller could not authenticate with the seller role.");
            Pass(3, "A manager-created seller account authenticates with the seller role.");

            SetAppProperty(nameof(App.CurrentUser), manager);
            RunMainWindowSmoke(application, "TIYA POS | مدیریت و فروش", (window, automation) =>
            {
                RequireVisible(window, "InventoryButton");
                RequireVisible(window, "UserManagementButton");
                RequireVisible(window, "ReportsButton");
                RequireVisible(window, "StoreSettingsButton");
                RequireVisible(window, "BackupButton");
                RequireNamed(window, "انتخاب کالا");
                RequireNamed(window, "سبد خرید");
                OpenAndVerifyManagerDialog(automation, window, "InventoryButton", "TIYA POS | کالا و انبار", "InventoryGrid");
                OpenAndVerifyManagerDialog(automation, window, "UserManagementButton", "مدیریت کاربران", "UsersGrid");
                OpenAndVerifyManagerDialog(automation, window, "ReportsButton", "گزارش‌ها و هزینه‌ها | TIYA POS", "TopProductsGrid");
                OpenAndVerifyManagerDialog(automation, window, "StoreSettingsButton", "تنظیمات فروشگاه", "PaymentMethodsGrid");
                OpenAndVerifyManagerDialog(automation, window, "BackupButton", "پشتیبان‌گیری و بازیابی", "BackupGrid");
            });
            Pass(2, "Manager main sales window opens and exposes manager-only navigation.");
            Pass(6, "Inventory dialog opens and exposes InventoryGrid.");
            Pass(7, "User management dialog opens and exposes UsersGrid.");
            Pass(8, "Reports dialog opens and exposes TopProductsGrid.");
            Pass(9, "Store settings dialog opens and exposes PaymentMethodsGrid.");
            Pass(10, "Backup dialog opens and exposes BackupGrid.");

            SetAppProperty(nameof(App.CurrentUser), sellerLogin.Session);
            RunMainWindowSmoke(application, "TIYA POS | فروشنده", (window, _) =>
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

            Console.WriteLine("SUMMARY | 10/10 Stage61 WPF bootstrap, role and manager-navigation checks passed.");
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
        var dialogClosed = 0;
        Exception? automationFailure = null;

        // This is the known-good FlaUI interaction sequence from the first
        // passing Stage61 Windows run. Keep UIA on its worker thread; WPF
        // PasswordBox input is focused and clipboard-filled on the STA thread.
        login.Closed += (_, _) => Interlocked.Exchange(ref dialogClosed, 1);

        var automationTask = Task.Run(() =>
        {
            try
            {
                using var automation = new UIA3Automation();
                var window = WaitForWindow(automation, "ورود به TIYA POS", TimeSpan.FromSeconds(25));

                var username = RequireDescendant(window, "UsernameBox");
                var displayName = RequireDescendant(window, "DisplayNameBox");
                var password = RequireDescendant(window, "PasswordBox");
                var confirm = RequireDescendant(window, "ConfirmBox");
                var submit = RequireDescendant(window, "SubmitButton");

                username.AsTextBox().Text = "stage61manager";
                displayName.AsTextBox().Text = "Stage 61 UI Automation";
                const string testPassword = "Stage61!Automation#2026";

                foreach (var automationId in new[] { "PasswordBox", "ConfirmBox" })
                {
                    var box = login.Dispatcher.Invoke(() =>
                    {
                        var control = (System.Windows.Controls.PasswordBox?)login.FindName(automationId)
                            ?? throw new InvalidOperationException(automationId + " was not found in the WPF namescope.");
                        control.Focus();
                        control.SelectAll();
                        System.Windows.Clipboard.SetText(testPassword);
                        return control;
                    });

                    Keyboard.TypeSimultaneously(
                        FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL,
                        FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_V);

                    var inputDeadline = DateTime.UtcNow.AddSeconds(3);
                    while (login.Dispatcher.Invoke(() => box.Password.Length) != testPassword.Length &&
                           DateTime.UtcNow < inputDeadline)
                        Thread.Sleep(50);

                    // Match the proven passing harness: PasswordBox is intentionally
                    // validated by received length here; successful authentication below
                    // verifies the actual credential without logging or exposing its value.
                    if (login.Dispatcher.Invoke(() => box.Password.Length) != testPassword.Length)
                        throw new InvalidOperationException(automationId + " did not receive the expected test credential length.");
                }

                login.Dispatcher.Invoke(() => System.Windows.Clipboard.Clear());
                Trace("INFO | Username, display name and both protected inputs populated through Windows UI Automation.");

                if (!submit.IsEnabled || submit.IsOffscreen)
                    throw new InvalidOperationException("Bootstrap submit control is disabled or off-screen.");

                submit.AsButton().Invoke();
                Trace("INFO | FlaUI InvokePattern requested the production bootstrap submit action.");

                var closeDeadline = DateTime.UtcNow.AddSeconds(12);
                while (Volatile.Read(ref dialogClosed) == 0 && DateTime.UtcNow < closeDeadline)
                    Thread.Sleep(100);

                if (Volatile.Read(ref dialogClosed) == 0)
                {
                    // Query validation only after the close wait: never poll the
                    // UIA tree while the modal WPF window is in its close path.
                    var message = window.FindFirstDescendant(cf => cf.ByAutomationId("MessageText"))?.AsLabel().Text;
                    throw new InvalidOperationException(
                        string.IsNullOrWhiteSpace(message)
                            ? "Bootstrap dialog remained open after InvokePattern; no validation message was exposed."
                            : "Bootstrap dialog remained open after submit: " + message);
                }

                Trace("PASS | FlaUI observed the production bootstrap dialog close.");
            }
            catch (Exception ex)
            {
                automationFailure = ex;
                Trace("FAIL | Bootstrap UIA worker: " + ex);
                try
                {
                    if (Volatile.Read(ref dialogClosed) == 0)
                        login.Dispatcher.BeginInvoke(new Action(login.Close), DispatcherPriority.Send);
                }
                catch { }
            }
        });

        var result = login.ShowDialog();
        Trace("INFO | Bootstrap modal returned: " + result);

        if (!automationTask.Wait(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("Bootstrap UI Automation worker did not finish after the modal dialog closed.");
        if (automationFailure is not null)
            throw new InvalidOperationException("Bootstrap UI Automation failed.", automationFailure);
        if (result != true || login.AuthenticatedSession is null || !login.AuthenticatedSession.IsManager)
            throw new InvalidOperationException("Initial manager was not created and authenticated by the WPF bootstrap dialog.");

        Trace("PASS | Initial manager authenticated through the real WPF bootstrap dialog.");
        return login.AuthenticatedSession;
    }

    private static void RunMainWindowSmoke(Application app, string expectedTitle, Action<AutomationElement, UIA3Automation> assertions)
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
                assertions(ui, automation);
                Trace("PASS | UIA assertions completed for " + expectedTitle);
            }
            catch (Exception ex)
            {
                failure = ex;
                Console.Error.WriteLine("FAIL | MainWindow UIA worker: " + ex);
            }
            finally { try { window.Dispatcher.BeginInvoke(new Action(window.Close), DispatcherPriority.Send); } catch { } }
        });
        var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        watchdog.Tick += (_, _) =>
        {
            watchdog.Stop();
            failure ??= new TimeoutException("MainWindow watchdog closed a stalled UI automation session: " + expectedTitle);
            try { window.Close(); } catch { }
        };
        watchdog.Start();
        window.ShowDialog();
        watchdog.Stop();
        if (!worker.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("MainWindow UIA worker did not finish for " + expectedTitle);
        if (failure is not null) throw new InvalidOperationException("MainWindow UI Automation failed for " + expectedTitle, failure);
    }

    private static void OpenAndVerifyManagerDialog(
        UIA3Automation automation,
        AutomationElement mainWindow,
        string buttonAutomationId,
        string dialogTitle,
        string requiredControlId)
    {
        var button = RequireDescendant(mainWindow, buttonAutomationId);
        if (!button.IsEnabled || button.IsOffscreen)
            throw new InvalidOperationException("Manager navigation button is unavailable: " + buttonAutomationId);

        Trace("INFO | Opening manager dialog through UIA: " + dialogTitle);
        button.AsButton().Invoke();
        var dialog = WaitForWindow(automation, dialogTitle, TimeSpan.FromSeconds(15));
        var control = RequireDescendant(dialog, requiredControlId);
        if (control.IsOffscreen)
            throw new InvalidOperationException("Required manager dialog control is off-screen: " + requiredControlId);

        dialog.AsWindow().Close();
        Thread.Sleep(150);
        Trace("PASS | Opened, verified and closed manager dialog: " + dialogTitle);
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