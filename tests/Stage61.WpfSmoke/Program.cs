using System.IO;
using System.Windows;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.UIA3;
using TiyaPos;
using TiyaPos.Services;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "tiya-stage61-wpf-uia-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("TIYA_DB_PATH", Path.Combine(root, "smoke.db"));
        Exception? automationFailure = null;

        try
        {
            var application = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var database = new PosDatabase();
            database.Initialize();

            var login = new LoginWindow(new AuthService(database)) { ShowBootstrap = true };
            var dialogClosed = 0;
            login.Closed += (_, _) => Interlocked.Exchange(ref dialogClosed, 1);
            // Do not call Application.Shutdown from Window.Closed here: this harness
            // drives ShowDialog directly without Application.Run, and explicit shutdown
            // can keep the modal dispatcher alive after DialogResult has been set.

            // FlaUI drives the actual WPF controls through Windows UI Automation while
            // ShowDialog pumps the STA dispatcher on this Windows runner.
            var automationTask = Task.Run(() =>
            {
                try
                {
                    using var automation = new UIA3Automation();
                    var desktop = automation.GetDesktop();
                    var deadline = DateTime.UtcNow.AddSeconds(25);
                    FlaUI.Core.AutomationElements.AutomationElement? window = null;
                    while (window is null && DateTime.UtcNow < deadline)
                    {
                        window = desktop.FindFirstChild(cf => cf.ByName("ورود به TIYA POS"));
                        if (window is null) Thread.Sleep(250);
                    }
                    if (window is null) throw new TimeoutException("WPF LoginWindow did not appear in the Windows UI Automation tree.");

                    var username = window.FindFirstDescendant(cf => cf.ByAutomationId("UsernameBox"))
                        ?? throw new InvalidOperationException("UsernameBox was not exposed to UI Automation.");
                    var displayName = window.FindFirstDescendant(cf => cf.ByAutomationId("DisplayNameBox"))
                        ?? throw new InvalidOperationException("DisplayNameBox was not exposed to UI Automation.");
                    var password = window.FindFirstDescendant(cf => cf.ByAutomationId("PasswordBox"))
                        ?? throw new InvalidOperationException("PasswordBox was not exposed to UI Automation.");
                    var confirm = window.FindFirstDescendant(cf => cf.ByAutomationId("ConfirmBox"))
                        ?? throw new InvalidOperationException("ConfirmBox was not exposed to UI Automation.");
                    var submit = window.FindFirstDescendant(cf => cf.ByAutomationId("SubmitButton"))
                        ?? throw new InvalidOperationException("SubmitButton was not exposed to UI Automation.");

                    username.AsTextBox().Text = "stage61manager";
                    displayName.AsTextBox().Text = "Stage 61 UI Automation";
                    const string testPassword = "Stage61!Automation#2026";
                    // Set clipboard and focus on the WPF STA dispatcher; use the same
                    // paste path for both protected controls. Never log password contents.
                    foreach (var name in new[] { "PasswordBox", "ConfirmBox" })
                    {
                        var box = login.Dispatcher.Invoke(() =>
                        {
                            var control = (System.Windows.Controls.PasswordBox)login.FindName(name);
                            control.Focus();
                            control.SelectAll();
                            System.Windows.Clipboard.SetText(testPassword);
                            return control;
                        });
                        Keyboard.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_V);
                        var deadlineInput = DateTime.UtcNow.AddSeconds(3);
                        while (login.Dispatcher.Invoke(() => box.Password.Length) != testPassword.Length && DateTime.UtcNow < deadlineInput)
                            Thread.Sleep(50);
                        if (login.Dispatcher.Invoke(() => box.Password.Length) != testPassword.Length)
                            throw new InvalidOperationException(name + " did not receive the expected password length.");
                    }
                    login.Dispatcher.Invoke(() => System.Windows.Clipboard.Clear());
                    Console.WriteLine("INFO | Both protected inputs received the expected length.");
                    submit.AsButton().Invoke();

                    // A click is not proof of successful bootstrap. Require the modal
                    // login window to disappear; otherwise report the UI validation text
                    // and let the catch block close the window instead of hanging CI.
                    var closeDeadline = DateTime.UtcNow.AddSeconds(12);
                    FlaUI.Core.AutomationElements.AutomationElement? remainingWindow = window;
                    do
                    {
                        if (Volatile.Read(ref dialogClosed) != 0) { remainingWindow = null; break; }
                        // Do not issue a synchronous UIA tree query against a modal
                        // window while its dispatcher may be closing. The WPF Closed
                        // event is the authoritative lifetime signal for this known window.
                        Thread.Sleep(100);
                    } while (DateTime.UtcNow < closeDeadline);

                    if (remainingWindow is not null)
                    {
                        var message = remainingWindow.FindFirstDescendant(cf => cf.ByAutomationId("MessageText"))?.AsLabel().Text;
                        throw new InvalidOperationException(
                            string.IsNullOrWhiteSpace(message)
                                ? "The bootstrap dialog remained open after submit; no validation message was exposed."
                                : "The bootstrap dialog remained open after submit: " + message);
                    }

                    Console.WriteLine("PASS | FlaUI submitted the initial-manager form and verified that the WPF dialog closed.");
                }
                catch (Exception ex)
                {
                    automationFailure = ex;
                    Console.Error.WriteLine("FAIL | UI Automation worker: " + ex);
                    try { if (Volatile.Read(ref dialogClosed) == 0) login.Dispatcher.BeginInvoke(() => login.Close()); } catch { }
                }
            });

            var dialogResult = login.ShowDialog();
            Console.WriteLine("INFO | Modal dialog returned: " + dialogResult);
            if (!automationTask.Wait(TimeSpan.FromSeconds(20)))
                throw new TimeoutException("UI Automation worker did not finish after the login dialog closed.");
            if (automationFailure is not null)
                throw new InvalidOperationException("Windows UI Automation failed.", automationFailure);
            if (dialogResult != true || login.AuthenticatedSession is null || !login.AuthenticatedSession.IsManager)
                throw new InvalidOperationException("UI Automation did not complete initial manager creation and authentication.");

            Console.WriteLine("PASS | WPF bootstrap flow created and authenticated the initial manager through real UI Automation.");
            Console.WriteLine("SCOPE | Windows UI Automation of username, display name, password, confirmation, and submit controls. No physical payment terminal or printer was connected.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL | WPF interactive UI Automation smoke: " + ex);
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", null);
        }
    }
}
