using System.Windows;
using TiyaPos.Services;
using TiyaPos.Configuration;

namespace TiyaPos;

public partial class App : Application
{
    public static PosDatabase Database { get; private set; } = null!;
    public static AuthService Auth { get; private set; } = null!;
    public static UserSession CurrentUser { get; private set; } = null!;
    public static FeatureProfile Features { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Features = FeatureProfile.Load();
        Database = new PosDatabase();
        Database.Initialize();
        Auth = new AuthService(Database);
#if DEBUG
        if (string.Equals(Environment.GetEnvironmentVariable("TIYA_POS_DEV_BYPASS_LOGIN"), "1", StringComparison.Ordinal))
        {
            try { CurrentUser = Auth.CreateDevelopmentBypassSession(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "ورود توسعه‌ای ناموفق", MessageBoxButton.OK, MessageBoxImage.Error); Shutdown(); return; }
        }
        else
#endif
        {
            var login = new LoginWindow(Auth);
            if (!Auth.HasAnyUser()) login.ShowBootstrap = true;
            if (login.ShowDialog() != true || login.AuthenticatedSession is null) { Shutdown(); return; }
            CurrentUser = login.AuthenticatedSession;
        }
        try { var backupSettings = new StoreSettingsService(Database).Load(); if (backupSettings.BackupScheduleEnabled) new BackupService(Database).CreateAutomaticScheduledBackup(backupSettings.BackupFrequency, backupSettings.BackupDirectory); } catch { /* startup must remain available; backup status is shown in manager panel */ }
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var main = new MainWindow(); MainWindow = main; main.Show();
    }
}
