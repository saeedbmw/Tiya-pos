using System.Net.Http;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using TiyaPos;
using TiyaPos.Configuration;
using TiyaPos.Services;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--woocommerce-read-smoke")
            return RunWooCommerceReadSmoke();
        if (args.Length == 1 && args[0] == "--bootstrap")
            return RunBootstrapProcess();
        if (args.Length == 2 && args[0] == "--role-smoke" && (args[1] == "manager" || args[1] == "seller"))
            return RunRoleSmokeProcess(args[1]);

        var root = Path.Combine(Path.GetTempPath(), "tiya-stage61-wpf-uia-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("TIYA_DB_PATH", Path.Combine(root, "smoke.db"));
        try
        {
            Trace("START | Stage61 WPF role automation");
            RunProvenBootstrapInIsolatedProcess();

            var database = new PosDatabase();
            database.Initialize();
            var auth = new AuthService(database);
            var managerResult = auth.Authenticate("stage61manager", "Stage61!Automation#2026");
            if (managerResult.Status != LoginStatus.Success || managerResult.Session is null || !managerResult.Session.IsManager)
                throw new InvalidOperationException("The manager created by the Stage60-reference bootstrap UI could not be authenticated by Stage61.");
            Pass(1, "Initial manager can be created and authenticated through the real WPF bootstrap dialog.");

            auth.CreateSeller(managerResult.Session, "stage61seller", "Stage61 Seller", "Stage61Seller!2026");
            const string uiSaleProductName = "کالای آزمون فروش Stage61";
            const long uiSalePriceToman = 125000;
            var uiSaleBarcode = "STAGE61-UIA-" + Guid.NewGuid().ToString("N");
            var uiSaleVariantId = new InventoryService(database, managerResult.Session).AddProduct(
                uiSaleProductName, "آزمون خودکار", uiSaleBarcode, "M", "مشکی",
                uiSalePriceToman, 50000, 5, 0);
            new InventoryService(database, managerResult.Session).AddSupplier(
                "Stage61 UIA Supplier", null, "Seeded for the real WPF purchase smoke.");
            var sellerLogin = auth.Authenticate("stage61seller", "Stage61Seller!2026");
            if (sellerLogin.Status != LoginStatus.Success || sellerLogin.Session is null || sellerLogin.Session.IsManager)
                throw new InvalidOperationException("The newly created seller could not authenticate with the seller role.");
            Pass(3, "A manager-created seller account authenticates with the seller role.");

            // Each role gets its own process and WPF Dispatcher. ExitAllFrames is
            // dispatcher-wide, so reusing one dispatcher for a second shell would
            // prematurely terminate the next UI loop after the manager window closes.
            RunRoleSmokeInIsolatedProcess("manager");
            Pass(2, "Manager main sales window opens and exposes manager-only navigation.");
            Pass(15, "Manager main window exposes the WooCommerce catalog navigation.");
            Pass(6, "Inventory dialog opens and exposes InventoryGrid.");
            Pass(7, "User management dialog opens and exposes UsersGrid.");
            Pass(8, "Reports dialog opens and exposes TopProductsGrid.");
            Pass(9, "Store settings dialog opens and exposes PaymentMethodsGrid.");
            Pass(10, "Backup dialog opens and exposes BackupGrid.");
            VerifyUiPurchase(database, uiSaleVariantId);
            Pass(12, "Manager completed a real WPF supplier purchase; receipt, purchase cost, supplier ledger, stock movement and audit were verified in SQLite.");

            RunRoleSmokeInIsolatedProcess("seller");
            Pass(16, "Seller main window hides the WooCommerce catalog navigation.");
            Pass(4, "Seller main sales window opens while manager-only controls are hidden.");
            Pass(5, "Seller-visible WPF text contains no purchase-price, profit or loss labels.");
            Pass(11, "Seller completed a real WPF checkout using card-to-card payment; invoice, payment, shift, stock movement and audit were verified in SQLite.");
            Pass(13, "Seller cancelled the invoice through WPF; mandatory reason, restored stock, retained payment history and cancellation audit were verified in SQLite.");

            Console.WriteLine("SUMMARY | 16/16 Stage61 WPF bootstrap, role, manager-navigation, WooCommerce role gate, purchase, seller-checkout and seller-cancellation checks passed.");
            Console.WriteLine("SCOPE | Real Windows UI Automation of bootstrap, manager/seller shells, role-based navigation including the manager-only WooCommerce catalog entry, supplier purchase, seller checkout and seller invoice cancellation. Physical card terminal and printer acceptance remain separate.");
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

    private static int RunWooCommerceReadSmoke()
    {
        try
        {
            var credentials = new WooCommerceCredentialsStore().Load();
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var service = new WooCommerceReadService(client, credentials);
            var categoriesTask = service.GetCategoriesAsync();
            var productsTask = service.GetProductsAsync();
            Task.WhenAll(categoriesTask, productsTask).GetAwaiter().GetResult();
            Console.WriteLine($"PASS | Authenticated read-only WooCommerce GET: {productsTask.Result.Count} products and {categoriesTask.Result.Count} categories.");
            Console.WriteLine("SCOPE | GET requests only. No WooCommerce data was modified; no credentials or product details were written to output.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL | WooCommerce read-only smoke: " + ex.GetType().Name + " | " + ex.Message);
            return 1;
        }
    }
    private static int RunRoleSmokeProcess(string role)
    {
        try
        {
            var application = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var database = new PosDatabase();
            database.Initialize();
            var auth = new AuthService(database);
            SetAppProperty(nameof(App.Database), database);
            SetAppProperty(nameof(App.Auth), auth);
            SetAppProperty(nameof(App.Features), new FeatureProfile { DisplayName = "Stage61 WPF Smoke" });
            application.InitializeComponent();

            var isManager = role == "manager";
            var result = isManager
                ? auth.Authenticate("stage61manager", "Stage61!Automation#2026")
                : auth.Authenticate("stage61seller", "Stage61Seller!2026");
            if (result.Status != LoginStatus.Success || result.Session is null || result.Session.IsManager != isManager)
                throw new InvalidOperationException("Could not authenticate the expected " + role + " session in its isolated WPF process.");
            SetAppProperty(nameof(App.CurrentUser), result.Session);
            if (!isManager)
                new ShiftService(database).OpenShift(result.Session, 0, "Stage61 WPF UI automation sale");

            string? invoiceManagementTitle = null;
            if (isManager)
            {
                var invoicePreview = new InvoiceManagementWindow(database, result.Session);
                invoiceManagementTitle = invoicePreview.Title;
                invoicePreview.Close();
                RunMainWindowSmoke(application, "TIYA POS | مدیریت و فروش", (window, automation) =>
                {
                    RequireVisible(window, "InventoryButton");
                    RequireVisible(window, "WooCommerceButton");
                    RequireVisible(window, "UserManagementButton");
                    RequireVisible(window, "ReportsButton");
                    RequireVisible(window, "StoreSettingsButton");
                    RequireVisible(window, "BackupButton");
                    RequireVisible(window, "InvoicesButton");
                    RequireNamed(window, "انتخاب کالا");
                    RequireNamed(window, "سبد خرید");
                    RequireVisible(window, "CancelInvoiceButton");
                    RunPurchaseThroughUi(automation, window);
                    OpenAndVerifyManagerDialog(automation, window, "UserManagementButton", "مدیریت کاربران", "UsersGrid");
                    OpenAndVerifyManagerDialog(automation, window, "ReportsButton", "گزارش‌ها و هزینه‌ها | TIYA POS", "TopProductsGrid");
                    OpenAndVerifyManagerDialog(automation, window, "StoreSettingsButton", "تنظیمات فروشگاه", "PaymentMethodsGrid");
                    OpenAndVerifyManagerDialog(automation, window, "BackupButton", "پشتیبان‌گیری و بازیابی", "BackupGrid");
                    OpenAndVerifyManagerDialog(automation, window, "InvoicesButton", invoiceManagementTitle!, "InvoiceGrid", "CancelButton", "ItemsGrid", "SearchBox");
                    Pass(14, "Manager invoice management window exposes invoice list, search, item details and cancellation controls.");
                });
            }
            else
            {
                RunMainWindowSmoke(application, "TIYA POS | فروشنده", (window, automation) =>
                {
                    RequireAbsent(window, "InventoryButton");
                    RequireAbsent(window, "WooCommerceButton");
                    RequireAbsent(window, "UserManagementButton");
                    RequireAbsent(window, "ReportsButton");
                    RequireAbsent(window, "StoreSettingsButton");
                    RequireAbsent(window, "BackupButton");
                    RequireAbsent(window, "InvoicesButton");
                    RequireNamed(window, "انتخاب کالا");
                    RequireNamed(window, "سبد خرید");
                    RequireVisible(window, "CancelInvoiceButton");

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

                    RunSellerSaleThroughUi(window, automation, database,
                        "کالای آزمون فروش Stage61", 125000);
                    var sellerSaleVariantId = FindUiSaleVariantId(database);
                    VerifyUiSale(database, sellerSaleVariantId, 125000);
                    RunSellerCancellationThroughUi(window, automation, database, sellerSaleVariantId, 125000);
                });
            }

            application.Shutdown();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL | Isolated " + role + " WPF UI automation: " + ex);
            return 1;
        }
    }

    private static void RunRoleSmokeInIsolatedProcess(string role)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The current executable path is unavailable.");
        var start = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--role-smoke");
        start.ArgumentList.Add(role);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the isolated " + role + " WPF smoke process.");
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Trace(role.ToUpperInvariant() + " | " + e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(role.ToUpperInvariant() + " | " + e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("The isolated " + role + " WPF smoke process exceeded two minutes.");
        }
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("The isolated " + role + " WPF smoke process failed with exit code " + process.ExitCode + ".");
        Trace("PASS | Isolated " + role + " WPF UI Automation process completed successfully.");
    }

    private static void RunProvenBootstrapInIsolatedProcess()
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The current executable path is unavailable.");
        var start = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        }
        start.ArgumentList.Add("--bootstrap");

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the isolated Stage60-reference bootstrap process.");
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Trace("BOOTSTRAP | " + e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("BOOTSTRAP | " + e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("The isolated Stage60-reference WPF bootstrap process exceeded two minutes.");
        }
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("The isolated Stage60-reference WPF bootstrap process failed with exit code " + process.ExitCode + ".");
        Trace("PASS | Isolated Stage60-reference WPF bootstrap process completed successfully.");
    }

    // This child-process entry point intentionally mirrors the successful Stage60
    // and first passing Stage61 harness: plain System.Windows.Application, direct
    // LoginWindow construction, FlaUI UIA worker, STA clipboard paste, and ShowDialog.
    private static int RunBootstrapProcess()
    {
        Exception? automationFailure = null;
        try
        {
            var application = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var database = new PosDatabase();
            database.Initialize();

            var login = new LoginWindow(new AuthService(database)) { ShowBootstrap = true };
            var dialogClosed = 0;
            login.Closed += (_, _) => Interlocked.Exchange(ref dialogClosed, 1);

            var automationTask = Task.Run(() =>
            {
                try
                {
                    using var automation = new UIA3Automation();
                    var desktop = automation.GetDesktop();
                    var deadline = DateTime.UtcNow.AddSeconds(25);
                    AutomationElement? window = null;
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

                    var closeDeadline = DateTime.UtcNow.AddSeconds(12);
                    AutomationElement? remainingWindow = window;
                    do
                    {
                        if (Volatile.Read(ref dialogClosed) != 0) { remainingWindow = null; break; }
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
            Console.Error.WriteLine("FAIL | WPF bootstrap interactive UI Automation smoke: " + ex);
            return 1;
        }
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
                Trace("DIAG | UIA worker leaving automation scope for " + expectedTitle);
            }
            catch (Exception ex)
            {
                failure = ex;
                Console.Error.WriteLine("FAIL | MainWindow UIA worker: " + ex);
            }
            finally
            {
                Trace("DIAG | UIA worker entered finally for " + expectedTitle);
                try
                {
                    var closeOperation = window.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        Trace("DIAG | MainWindow close callback entered for " + expectedTitle);
                        window.Close();
                        Trace("DIAG | MainWindow close callback returned for " + expectedTitle);
                    }), DispatcherPriority.Send);
                    Trace("DIAG | MainWindow close callback queued; dispatcher operation=" + closeOperation.Status);
                }
                catch (Exception closeError) { Console.Error.WriteLine("DIAG | Could not queue MainWindow close: " + closeError); }
            }
        });
        // MainWindow is modeless in the real application (App.OnStartup calls Show()).
        // Keep the STA dispatcher pumping until Closed instead of wrapping the shell
        // in a nested modal ShowDialog loop.
        var frame = new DispatcherFrame();
        window.Closed += (_, _) =>
        {
            Trace("DIAG | MainWindow Closed event observed for " + expectedTitle);
            // ExitAllFrames requests dispatcher-loop termination and posts the
            // required wake-up, avoiding a dormant nested frame after Closed.
            Dispatcher.ExitAllFrames();
            Trace("DIAG | Dispatcher.ExitAllFrames requested after Closed.");
        };
        var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        watchdog.Tick += (_, _) =>
        {
            watchdog.Stop();
            Trace("DIAG | MainWindow watchdog fired for " + expectedTitle);
            failure ??= new TimeoutException("MainWindow watchdog closed a stalled UI automation session: " + expectedTitle);
            try { window.Close(); } catch (Exception closeError) { Console.Error.WriteLine("DIAG | Watchdog close failed: " + closeError); }
        };
        watchdog.Start();
        Trace("DIAG | Showing modeless MainWindow for " + expectedTitle);
        window.Show();
        Trace("DIAG | Entering dispatcher frame for " + expectedTitle);
        Dispatcher.PushFrame(frame);
        Trace("DIAG | Dispatcher frame returned for " + expectedTitle);
        watchdog.Stop();
        Trace("DIAG | Waiting for UIA worker completion for " + expectedTitle + "; task status=" + worker.Status);
        if (!worker.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("MainWindow UIA worker did not finish for " + expectedTitle);
        Trace("DIAG | UIA worker completed for " + expectedTitle);
        if (failure is not null) throw new InvalidOperationException("MainWindow UI Automation failed for " + expectedTitle, failure);
    }

    private static void InvokeButton(AutomationElement element)
    {
        try { element.AsButton().Invoke(); }
        catch (FlaUI.Core.Exceptions.PatternNotSupportedException)
        {
            Mouse.Click(element.GetClickablePoint());
        }
    }

    private static void RunPurchaseThroughUi(UIA3Automation automation, AutomationElement mainWindow)
    {
        var inventoryButton = RequireDescendant(mainWindow, "InventoryButton");
        InvokeButton(inventoryButton);
        var dialog = WaitForWindow(automation, "TIYA POS | کالا و انبار", TimeSpan.FromSeconds(12), mainWindow);

        var supplierCombo = RequireDescendant(dialog, "SupplierCombo").AsComboBox();
        supplierCombo.Expand();
        var supplierDeadline = DateTime.UtcNow.AddSeconds(5);
        while (supplierCombo.Items.Length == 0 && DateTime.UtcNow < supplierDeadline)
            Thread.Sleep(100);
        if (supplierCombo.Items.Length == 0)
            throw new InvalidOperationException("The newly created supplier was not exposed in the purchase supplier list.");
        supplierCombo.Select(0);
        supplierCombo.Collapse();

        RequireDescendant(dialog, "SearchBox").AsTextBox().Text = "کالای آزمون فروش Stage61";
        var grid = RequireDescendant(dialog, "InventoryGrid");
        var rowDeadline = DateTime.UtcNow.AddSeconds(8);
        AutomationElement? row = null;
        while (DateTime.UtcNow < rowDeadline)
        {
            row = grid.FindFirstDescendant(cf => cf.ByControlType(ControlType.DataItem));
            if (row is not null) break;
            Thread.Sleep(100);
        }
        if (row is null)
            throw new InvalidOperationException("The seeded product was not visible in the manager inventory grid.");
        row.Patterns.SelectionItem.Pattern.Select();

        RequireDescendant(dialog, "PurchaseQuantity").AsTextBox().Text = "2";
        RequireDescendant(dialog, "PurchaseUnitCost").AsTextBox().Text = "42500";
        RequireDescendant(dialog, "SupplierInvoice").AsTextBox().Text = "STAGE61-UIA-PURCHASE-001";
        InvokeButton(WaitForDescendant(dialog, "افزودن تنوع انتخاب‌شده به رسید", TimeSpan.FromSeconds(5)));

        var draftGrid = RequireDescendant(dialog, "PurchaseDraftGrid");
        var draftDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < draftDeadline &&
               draftGrid.FindAllDescendants(cf => cf.ByControlType(ControlType.DataItem)).Length == 0)
            Thread.Sleep(100);
        if (draftGrid.FindAllDescendants(cf => cf.ByControlType(ControlType.DataItem)).Length != 1)
            throw new InvalidOperationException("The purchase line was not added exactly once to the WPF receipt draft.");

        InvokeButton(WaitForDescendant(dialog, "ثبت نهایی رسید چندقلمی", TimeSpan.FromSeconds(5)));
        var statusDeadline = DateTime.UtcNow.AddSeconds(8);
        var committed = false;
        while (DateTime.UtcNow < statusDeadline)
        {
            var status = RequireDescendant(dialog, "StatusText").Name;
            if (status.Contains("رسید خرید شماره", StringComparison.Ordinal) &&
                status.Contains("با 1 قلم ثبت شد", StringComparison.Ordinal))
            {
                committed = true;
                break;
            }
            Thread.Sleep(100);
        }
        if (!committed)
            throw new TimeoutException("The manager inventory window did not confirm the purchase receipt commit.");
        dialog.AsWindow().Close();
    }

    private static void VerifyUiPurchase(PosDatabase database, long variantId)
    {
        using var db = database.OpenConnection();
        long receiptId;
        long supplierId;
        using (var receipt = db.CreateCommand())
        {
            receipt.CommandText = """
                SELECT id,supplier_id,total_toman
                FROM purchase_receipts
                WHERE invoice_number='STAGE61-UIA-PURCHASE-001' AND created_by='stage61manager'
                """;
            using var reader = receipt.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("The WPF manager purchase did not persist its supplier receipt.");
            receiptId = reader.GetInt64(0);
            if (reader.IsDBNull(1))
                throw new InvalidOperationException("The WPF purchase receipt was not associated with its selected supplier.");
            supplierId = reader.GetInt64(1);
            if (reader.GetInt64(2) != 85000 || reader.Read())
                throw new InvalidOperationException("The WPF purchase receipt total was incorrect or duplicated.");
        }

        long Scalar(string sql)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$receipt", receiptId);
            command.Parameters.AddWithValue("$variant", variantId);
            command.Parameters.AddWithValue("$supplier", supplierId);
            return Convert.ToInt64(command.ExecuteScalar());
        }

        if (Scalar("SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id=$receipt AND variant_id=$variant AND quantity=2 AND unit_cost_toman=42500 AND line_total_toman=85000") != 1)
            throw new InvalidOperationException("The WPF purchase line did not persist the exact quantity and manager-entered unit cost.");
        if (Scalar("SELECT stock_quantity FROM variants WHERE id=$variant") != 7)
            throw new InvalidOperationException("The WPF purchase did not increase the seeded stock from five to seven.");
        if (Scalar("SELECT purchase_price_toman FROM variants WHERE id=$variant") != 42500)
            throw new InvalidOperationException("The WPF purchase did not update the manager-only purchase price.");
        if (Scalar("SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase' AND reference_id=$receipt AND variant_id=$variant AND movement_type='purchase' AND quantity_delta=2") != 1)
            throw new InvalidOperationException("The WPF purchase stock movement was not persisted exactly once.");
        if (Scalar("SELECT COUNT(*) FROM supplier_ledger WHERE supplier_id=$supplier AND receipt_id=$receipt AND entry_type='purchase' AND amount_toman=85000") != 1)
            throw new InvalidOperationException("The WPF purchase did not create the expected supplier payable ledger entry.");
        if (Scalar("SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_type='purchase_receipt' AND entity_id=$receipt") != 1)
            throw new InvalidOperationException("The WPF purchase audit event was not persisted exactly once.");
        Trace("PASS | SQLite verified one manager purchase receipt, exact supplier and line totals, purchase cost, stock increase, supplier ledger, stock movement and audit event.");
    }

    private static void RunSellerSaleThroughUi(
        AutomationElement mainWindow,
        UIA3Automation automation,
        PosDatabase database,
        string productName,
        long amountToman)
    {
        var mainEdits = mainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit));
        if (mainEdits.Length < 2)
            throw new InvalidOperationException("Sales search and discount text boxes were not exposed to UI Automation.");
        mainEdits[0].AsTextBox().Text = productName;

        var addButton = WaitForDescendantByAutomationId(mainWindow, "AddProductButton", TimeSpan.FromSeconds(10));
        addButton.AsButton().Invoke();

        var checkoutButton = WaitForDescendantByAutomationId(mainWindow, "CheckoutCashButton", TimeSpan.FromSeconds(8));
        checkoutButton.AsButton().Invoke();

        var paymentWindow = WaitForWindow(automation, "تسویه فاکتور", TimeSpan.FromSeconds(10), mainWindow);
        var methods = new PaymentMethodService(database).GetActive();
        var cardTransferIndex = methods.ToList().FindIndex(x => x.MethodId == "card_transfer");
        if (cardTransferIndex < 0)
            throw new InvalidOperationException("The seeded card-to-card payment method is unavailable.");
        var amountBoxes = paymentWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit));
        if (amountBoxes.Length != methods.Count)
            throw new InvalidOperationException($"Expected {methods.Count} payment amount inputs, found {amountBoxes.Length}.");
        foreach (var amountBox in amountBoxes)
            amountBox.AsTextBox().Text = "0";
        amountBoxes[cardTransferIndex].AsTextBox().Text =
            amountToman.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var confirmButton = WaitForDescendantByAutomationId(paymentWindow, "ConfirmPaymentButton", TimeSpan.FromSeconds(5));
        confirmButton.AsButton().Invoke();

        var receiptPrompt = WaitForWindow(automation, "چاپ رسید", TimeSpan.FromSeconds(12), mainWindow);
        var promptButtons = receiptPrompt.FindAllDescendants(cf => cf.ByControlType(ControlType.Button));
        if (promptButtons.Length < 2)
            throw new InvalidOperationException("The post-checkout receipt prompt did not expose its Yes/No buttons.");
        promptButtons[^1].AsButton().Invoke();

        var deadline = DateTime.UtcNow.AddSeconds(8);
        var committedStatusSeen = false;
        while (DateTime.UtcNow < deadline)
        {
            var visibleText = mainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Select(element => element.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name));
            if (visibleText.Any(name => name.Contains("با موفقیت ثبت شد", StringComparison.Ordinal)))
            {
                committedStatusSeen = true;
                break;
            }
            Thread.Sleep(100);
        }
        if (!committedStatusSeen)
            throw new TimeoutException("The sales window did not expose the successful invoice-commit status after payment.");
    }

    private static AutomationElement WaitForDescendantByAutomationId(
        AutomationElement root,
        string automationId,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var element = root.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
            if (element is not null) return element;
            Thread.Sleep(100);
        }
        throw new TimeoutException("UI Automation could not find the expected control id: " + automationId);
    }
    private static AutomationElement WaitForDescendant(
        AutomationElement root,
        string name,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var element = root.FindFirstDescendant(cf => cf.ByName(name));
            if (element is not null) return element;
            Thread.Sleep(100);
        }
        throw new TimeoutException("UI Automation could not find the expected control: " + name);
    }

    private static void VerifyUiSale(PosDatabase database, long variantId, long amountToman)
    {
        using var db = database.OpenConnection();
        long saleId;
        using (var sale = db.CreateCommand())
        {
            sale.CommandText = """
                SELECT s.id,s.total_toman,s.shift_id
                FROM sales s
                JOIN sale_lines l ON l.sale_id=s.id
                WHERE l.variant_id=$variant AND s.created_by='stage61seller'
                ORDER BY s.id
                """;
            sale.Parameters.AddWithValue("$variant", variantId);
            using var reader = sale.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("The WPF checkout did not persist a sale for the seeded test variant.");
            saleId = reader.GetInt64(0);
            if (reader.GetInt64(1) != amountToman)
                throw new InvalidOperationException("The persisted invoice total differs from the amount entered in the payment dialog.");
            if (reader.IsDBNull(2))
                throw new InvalidOperationException("The persisted sale is not associated with the seller's open shift.");
            if (reader.Read())
                throw new InvalidOperationException("The WPF checkout created more than one sale for the test variant.");
        }

        long Scalar(string sql)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$sale", saleId);
            command.Parameters.AddWithValue("$variant", variantId);
            return Convert.ToInt64(command.ExecuteScalar());
        }

        if (Scalar("SELECT COUNT(*) FROM sale_payments WHERE sale_id=$sale AND method_id='card_transfer' AND amount_toman=" + amountToman) != 1)
            throw new InvalidOperationException("The card-to-card payment allocation was not persisted exactly as entered.");
        if (Scalar("SELECT stock_quantity FROM variants WHERE id=$variant") != 6)
            throw new InvalidOperationException("After the verified two-unit purchase, the seller checkout did not reduce stock from seven to six.");
        if (Scalar("SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=$sale AND variant_id=$variant AND movement_type='sale' AND quantity_delta=-1") != 1)
            throw new InvalidOperationException("The sale stock movement was not persisted exactly once.");
        if (Scalar("SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_type='sale' AND entity_id=$sale") != 1)
            throw new InvalidOperationException("The immutable sale-created audit event was not persisted exactly once.");
        Trace("PASS | SQLite verified one seller invoice, exact card-to-card payment, shift link, stock decrement, stock movement and audit event.");
    }

    private static long FindUiSaleVariantId(PosDatabase database)
    {
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id FROM variants WHERE barcode LIKE 'STAGE61-UIA-%' ORDER BY id LIMIT 1";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void RunSellerCancellationThroughUi(
        AutomationElement mainWindow,
        UIA3Automation automation,
        PosDatabase database,
        long variantId,
        long amountToman)
    {
        const string reason = "لغو آزمایشی از رابط فروشنده Stage61";
        long saleId;
        string invoice;
        using (var db = database.OpenConnection())
        using (var sale = db.CreateCommand())
        {
            sale.CommandText = """
                SELECT s.id,s.invoice_number
                FROM sales s
                JOIN sale_lines l ON l.sale_id=s.id
                WHERE l.variant_id=$variant AND s.created_by='stage61seller' AND s.cancelled_at IS NULL
                ORDER BY s.id DESC LIMIT 1
                """;
            sale.Parameters.AddWithValue("$variant", variantId);
            using var reader = sale.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("The seller checkout invoice could not be found before cancellation.");
            saleId = reader.GetInt64(0);
            invoice = reader.GetString(1);
        }

        long Scalar(string sql)
        {
            using var db = database.OpenConnection();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$sale", saleId);
            command.Parameters.AddWithValue("$variant", variantId);
            command.Parameters.AddWithValue("$amount", amountToman);
            command.Parameters.AddWithValue("$reason", reason);
            return Convert.ToInt64(command.ExecuteScalar());
        }

        if (Scalar("SELECT stock_quantity FROM variants WHERE id=$variant") != 6)
            throw new InvalidOperationException("Stock was not six units immediately before seller cancellation.");

        InvokeButton(RequireDescendant(mainWindow, "CancelInvoiceButton"));
        var emptyReasonDialog = WaitForWindow(automation, "لغو فاکتور", TimeSpan.FromSeconds(5), mainWindow);
        var emptyReasonEdits = emptyReasonDialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit));
        if (emptyReasonEdits.Length != 2)
            throw new InvalidOperationException("The cancellation dialog did not expose exactly the invoice and mandatory-reason inputs.");
        emptyReasonEdits[0].AsTextBox().Text = invoice;
        emptyReasonEdits[1].AsTextBox().Text = "";
        InvokeButton(WaitForDescendantByAutomationId(emptyReasonDialog, "ConfirmCancellationButton", TimeSpan.FromSeconds(5)));

        var validationMessage = WaitForWindow(automation, "لغو فاکتور ناموفق", TimeSpan.FromSeconds(5), mainWindow);
        var validationText = validationMessage.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Select(x => x.Name).FirstOrDefault(x => x.Contains("شرح دلیل لغو الزامی است", StringComparison.Ordinal));
        if (validationText is null)
            throw new InvalidOperationException("The WPF cancellation flow did not explain that a reason is mandatory.");
        if (Scalar("SELECT COUNT(*) FROM sales WHERE id=$sale AND cancelled_at IS NOT NULL") != 0 ||
            Scalar("SELECT stock_quantity FROM variants WHERE id=$variant") != 6)
            throw new InvalidOperationException("Submitting a blank cancellation reason changed the invoice or stock.");
        Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.ENTER);
        Thread.Sleep(300);

        InvokeButton(RequireDescendant(mainWindow, "CancelInvoiceButton"));
        var cancellationDialog = WaitForWindow(automation, "لغو فاکتور", TimeSpan.FromSeconds(5), mainWindow);
        var edits = cancellationDialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit));
        if (edits.Length != 2)
            throw new InvalidOperationException("The cancellation dialog did not expose both required inputs on retry.");
        edits[0].AsTextBox().Text = invoice;
        edits[1].AsTextBox().Text = reason;
        InvokeButton(WaitForDescendant(cancellationDialog, "تأیید لغو فاکتور", TimeSpan.FromSeconds(5)));

        var successMessage = WaitForWindow(automation, "لغو فاکتور", TimeSpan.FromSeconds(5), mainWindow);
        if (successMessage.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit)).Length != 0)
            throw new InvalidOperationException("The cancellation input dialog remained open instead of showing the completion acknowledgement.");
        if (Scalar("SELECT COUNT(*) FROM sales WHERE id=$sale AND cancelled_at IS NOT NULL AND cancelled_by='stage61seller' AND cancellation_reason=$reason") != 1)
            throw new InvalidOperationException("The cancelled invoice, seller identity or mandatory reason was not persisted.");
        if (Scalar("SELECT stock_quantity FROM variants WHERE id=$variant") != 7)
            throw new InvalidOperationException("Cancelling the seller invoice did not restore stock from six to seven.");
        if (Scalar("SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=$sale AND variant_id=$variant AND movement_type='sale_cancelled' AND quantity_delta=1") != 1)
            throw new InvalidOperationException("The cancellation stock movement was not persisted exactly once.");
        if (Scalar("SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled' AND entity_type='sale' AND entity_id=$sale AND actor='stage61seller'") != 1)
            throw new InvalidOperationException("The seller cancellation audit event was not persisted exactly once.");
        if (Scalar("SELECT COUNT(*) FROM sale_payments WHERE sale_id=$sale AND method_id='card_transfer' AND amount_toman=$amount") != 1)
            throw new InvalidOperationException("The original card-to-card payment history was unexpectedly changed during cancellation.");
        if (Scalar("SELECT COUNT(*) FROM pragma_table_info('sale_payments') WHERE name IN ('reference','card_number')") != 0)
            throw new InvalidOperationException("A card reference or card-number field was found in the payment schema.");
        Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.ENTER);
        Thread.Sleep(300);
        Trace("PASS | Seller cancelled the WPF invoice with a mandatory reason; blank reason had no side effects, stock restored once, original payment retained, and audit verified.");
    }

    private static void OpenAndVerifyManagerDialog(
        UIA3Automation automation,
        AutomationElement mainWindow,
        string buttonAutomationId,
        string dialogTitle,
        string requiredControlId,
        params string[] additionalControlIds)
    {
        var button = RequireDescendant(mainWindow, buttonAutomationId);
        if (!button.IsEnabled || button.IsOffscreen)
            throw new InvalidOperationException("Manager navigation button is unavailable: " + buttonAutomationId);

        Trace("INFO | Opening manager dialog through UIA: " + dialogTitle);
        button.AsButton().Invoke();
        var dialog = WaitForWindow(automation, dialogTitle, TimeSpan.FromSeconds(15), mainWindow);
        var control = RequireDescendant(dialog, requiredControlId);
        if (control.IsOffscreen)
            throw new InvalidOperationException("Required manager dialog control is off-screen: " + requiredControlId);
        foreach (var additionalControlId in additionalControlIds)
        {
            var additionalControl = RequireDescendant(dialog, additionalControlId);
            if (additionalControl.IsOffscreen)
                throw new InvalidOperationException("Required manager dialog control is off-screen: " + additionalControlId);
        }

        dialog.AsWindow().Close();
        Thread.Sleep(150);
        Trace("PASS | Opened, verified and closed manager dialog: " + dialogTitle);
    }

    private static AutomationElement WaitForWindow(
        UIA3Automation automation,
        string title,
        TimeSpan timeout,
        AutomationElement? owner = null)
    {
        var desktop = automation.GetDesktop();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            // WPF ShowDialog windows with an Owner can be exposed beneath the
            // owner in the UIA tree instead of as direct desktop children.
            var window = owner?.FindFirstDescendant(cf => cf.ByName(title))
                ?? desktop.FindFirstChild(cf => cf.ByName(title));
            if (window is not null) return window;
            Thread.Sleep(200);
        }
        throw new TimeoutException("WPF window did not appear in UI Automation under its owner or desktop: " + title);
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
        Console.WriteLine($"PASS {number} | {message}");

    private static void Trace(string message)
    {
        Console.WriteLine(message);
        Console.Out.Flush();
    }
}