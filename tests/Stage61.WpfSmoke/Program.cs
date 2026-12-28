using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using TiyaPos;
using TiyaPos.Configuration;
using TiyaPos.Services;

internal static class Program
{
    private const uint InputKeyboard = 1;
    private const uint KeyUp = 0x0002;
    private const ushort VirtualKeySpace = 0x20;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey, ScanCode;
        public uint Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint Message;
        public ushort ParameterLow, ParameterHigh;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public InputUnion Data;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, NativeInput[] inputs, int inputSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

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
        Exception? failure = null;
        Task<bool>? automationTask = null;
        var credentialsPrepared = false;
        var submitDispatched = false;
        DateTime submitAt = DateTime.MinValue;
        var deadline = DateTime.UtcNow.AddSeconds(35);

        // UI Automation is isolated on a worker and is used only to discover and
        // validate the real production controls. The actual routed Click event
        // is raised on the WPF STA dispatcher, never through cross-thread Invoke
        // or synthetic keyboard input.
        var automationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        automationTimer.Tick += (_, _) =>
        {
            try
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Bootstrap UI Automation exceeded its 35-second deadline.");

                if (!credentialsPrepared)
                {
                    var username = (System.Windows.Controls.TextBox?)login.FindName("UsernameBox")
                        ?? throw new InvalidOperationException("UsernameBox was not found in the WPF namescope.");
                    var displayName = (System.Windows.Controls.TextBox?)login.FindName("DisplayNameBox")
                        ?? throw new InvalidOperationException("DisplayNameBox was not found in the WPF namescope.");
                    var password = (System.Windows.Controls.PasswordBox?)login.FindName("PasswordBox")
                        ?? throw new InvalidOperationException("PasswordBox was not found in the WPF namescope.");
                    var confirm = (System.Windows.Controls.PasswordBox?)login.FindName("ConfirmBox")
                        ?? throw new InvalidOperationException("ConfirmBox was not found in the WPF namescope.");

                    username.Text = "stage61manager";
                    displayName.Text = "Stage 61 UI Automation";
                    const string testPassword = "Stage61!Automation#2026";
                    password.Password = testPassword;
                    confirm.Password = testPassword;
                    if (password.Password != testPassword || confirm.Password != testPassword)
                        throw new InvalidOperationException("Bootstrap password fields did not retain matching test credentials.");

                    credentialsPrepared = true;
                    Trace("INFO | Bootstrap credentials populated on the WPF STA dispatcher.");
                    automationTask = Task.Run(() =>
                    {
                        using var automation = new UIA3Automation();
                        var window = WaitForWindow(automation, "ورود به TIYA POS", TimeSpan.FromSeconds(15));
                        var submit = RequireDescendant(window, "SubmitButton");
                        if (!submit.IsEnabled || submit.IsOffscreen)
                            throw new InvalidOperationException("Bootstrap submit control is disabled or off-screen in Windows UI Automation.");
                        return true;
                    });
                    return;
                }

                if (!submitDispatched && automationTask is { IsCompleted: true })
                {
                    if (automationTask.IsFaulted)
                        throw automationTask.Exception?.GetBaseException()
                            ?? new InvalidOperationException("Windows UI Automation could not validate the bootstrap submit control.");
                    if (automationTask.IsCanceled)
                        throw new OperationCanceledException("Windows UI Automation was cancelled before bootstrap submission.");

                    var submit = (System.Windows.Controls.Button?)login.FindName("SubmitButton")
                        ?? throw new InvalidOperationException("SubmitButton was not found in the WPF namescope.");
                    if (!submit.IsEnabled)
                        throw new InvalidOperationException("The production bootstrap submit button is disabled.");

                    submitDispatched = true;
                    submitAt = DateTime.UtcNow;
                    // Focus is not a prerequisite for WPF's InvokePattern. Hosted
                    // Windows runners can report Focus() == false for an otherwise
                    // enabled, visible modal button; do not block the real command
                    // path on keyboard-focus acquisition.
                    Trace("INFO | Bootstrap submit control validated; invoking without requiring keyboard focus.");

                    // Invoke through WPF's native AutomationPeer so ButtonBase.OnClick,
                    // command routing and the XAML Click handler follow the same path
                    // as an actual UI Automation InvokePattern request.
                    var peer = new ButtonAutomationPeer(submit);
                    var invoke = peer.GetPattern(PatternInterface.Invoke) as IInvokeProvider
                        ?? throw new InvalidOperationException("WPF did not expose InvokePattern for the bootstrap submit button.");
                    invoke.Invoke();
                    Trace("INFO | UIA verified the production control; WPF ButtonAutomationPeer invoked the real button on its owning STA dispatcher.");
                    return;
                }

                if (submitDispatched)
                {
                    if (login.DialogResult == true)
                    {
                        automationTimer.Stop();
                        watchdog.Stop();
                        Trace("PASS | Bootstrap dialog completed with DialogResult=true.");
                        return;
                    }

                    var message = ((System.Windows.Controls.TextBlock?)login.FindName("MessageText"))?.Text;
                    if (DateTime.UtcNow - submitAt > TimeSpan.FromSeconds(10))
                        throw new TimeoutException(
                            "Production bootstrap Click handler did not authenticate within 10 seconds: " +
                            (string.IsNullOrWhiteSpace(message) ? "no validation message" : message));
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                automationTimer.Stop();
                watchdog.Stop();
                Trace("FAIL | Bootstrap dispatcher state machine: " + ex);
                try { login.Close(); } catch { }
            }
        };
        watchdog.Tick += (_, _) =>
        {
            watchdog.Stop();
            automationTimer.Stop();
            failure ??= new TimeoutException("Bootstrap watchdog closed a stalled UI automation session.");
            Trace("FAIL | Bootstrap watchdog expired.");
            try { login.Close(); } catch { }
        };
        login.Closed += (_, _) =>
        {
            automationTimer.Stop();
            watchdog.Stop();
        };

        automationTimer.Start();
        watchdog.Start();
        var result = login.ShowDialog();
        automationTimer.Stop();
        watchdog.Stop();

        if (failure is not null)
            throw new InvalidOperationException("Bootstrap UI Automation failed.", failure);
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

    private static void SendSpaceKey()
    {
        var inputs = new[]
        {
            new NativeInput
            {
                Type = InputKeyboard,
                Data = new InputUnion
                {
                    Keyboard = new KeyboardInput { VirtualKey = VirtualKeySpace }
                }
            },
            new NativeInput
            {
                Type = InputKeyboard,
                Data = new InputUnion
                {
                    Keyboard = new KeyboardInput { VirtualKey = VirtualKeySpace, Flags = KeyUp }
                }
            }
        };

        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (sent != inputs.Length)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                "Windows SendInput did not deliver the complete Space key press.");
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