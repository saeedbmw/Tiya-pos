using System.Windows;
using TiyaPos.Services;

namespace TiyaPos;

public partial class UserManagementWindow : Window
{
    private readonly AuthService _auth; private readonly UserSession _actor;
    public UserManagementWindow(AuthService auth,UserSession actor) { InitializeComponent();
        WindowLayoutService.ApplyFixed(this, 900, 720); _auth=auth; _actor=actor; Refresh(); }
    private void Refresh() { UsersGrid.ItemsSource=_auth.ListUsers(_actor).Select(x=>new UserRow(x.Username,x.DisplayName,x.Role=="manager"?"مدیر":"فروشنده",x.Active)).ToList(); }
    private void Create_Click(object sender,RoutedEventArgs e) { try { _auth.CreateSeller(_actor,NewUsername.Text,NewDisplayName.Text,NewPassword.Password); NewUsername.Clear();NewDisplayName.Clear();NewPassword.Clear();Refresh();MessageBox.Show("حساب فروشنده ایجاد شد."); } catch(Exception ex) { MessageBox.Show(ex.Message,"خطا",MessageBoxButton.OK,MessageBoxImage.Warning); } }
    private void Activate_Click(object sender,RoutedEventArgs e) => ChangeSelectedStatus(true);
    private void Deactivate_Click(object sender,RoutedEventArgs e) => ChangeSelectedStatus(false);
    private void ChangeSelectedStatus(bool active)
    {
        if (UsersGrid.SelectedItem is not UserRow selected) { MessageBox.Show("ابتدا یک حساب را انتخاب کنید."); return; }
        var action = active ? "فعال شود" : "غیرفعال شود";
        if (MessageBox.Show($"حساب {selected.Username} {action}؟", "تأیید عملیات", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { _auth.SetUserActive(_actor, selected.Username, active); Refresh(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private sealed record UserRow(string Username,string DisplayName,string RoleText,bool Active);
}
