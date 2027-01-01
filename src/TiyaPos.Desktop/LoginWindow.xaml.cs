using System.Windows;
using TiyaPos.Services;

namespace TiyaPos;

public partial class LoginWindow : Window
{
    private readonly AuthService _auth;
    public bool ShowBootstrap { get; set; }
    public UserSession? AuthenticatedSession { get; private set; }
    public LoginWindow(AuthService auth) { InitializeComponent(); _auth=auth; Loaded += (_,_) => ApplyMode(); }
    private void ApplyMode()
    {
        if (!ShowBootstrap) return;
        Heading.Text="راه‌اندازی اولیه | ساخت مدیر اصلی"; DisplayNameLabel.Visibility=DisplayNameBox.Visibility=ConfirmLabel.Visibility=ConfirmBox.Visibility=Visibility.Visible; RecoveryButton.Visibility=Visibility.Collapsed; SubmitButton.Content="ساخت حساب مدیر";
    }
    private void Close_Click(object sender,RoutedEventArgs e) => Close();
    private void Recovery_Click(object sender,RoutedEventArgs e)
    {
        MessageText.Text="این قابلیت در نسخه‌های بعدی فعال می‌شود.";
    }
    private void Submit_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            if(ShowBootstrap)
            {
                if(PasswordBox.Password!=ConfirmBox.Password) { MessageText.Text="تکرار رمز عبور یکسان نیست."; return; }
                _auth.CreateInitialManager(UsernameBox.Text,DisplayNameBox.Text,PasswordBox.Password);
                var result=_auth.Authenticate(UsernameBox.Text,PasswordBox.Password);
                if(result.Status!=LoginStatus.Success) throw new InvalidOperationException("ساخت حساب انجام شد؛ لطفاً دوباره وارد شوید.");
                AuthenticatedSession=result.Session; DialogResult=true; return;
            }
            var login=_auth.Authenticate(UsernameBox.Text,PasswordBox.Password);
            if(login.Status==LoginStatus.Success) { AuthenticatedSession=login.Session; DialogResult=true; return; }
            MessageText.Text=login.Status switch { LoginStatus.Locked => $"حساب به‌دلیل تلاش ناموفق قفل است. زمان بازگشایی: {login.LockedUntil?.ToLocalTime():HH:mm:ss}", LoginStatus.Disabled=>"این حساب غیرفعال است.", _=>"نام کاربری یا رمز عبور صحیح نیست." };
        }
        catch(Exception ex) { MessageText.Text=ex.Message; }
    }
}
