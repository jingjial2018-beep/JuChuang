using System.Windows;
using JuChuang.Services;

namespace JuChuang;

public partial class LockPasswordDialog : Window
{
    private readonly bool _changeExisting;
    private bool _isSubmitting;

    public LockPasswordDialog(bool changeExisting = false)
    {
        InitializeComponent();
        _changeExisting = changeExisting;
        FixedModalWindow.Attach(this);
        if (changeExisting)
        {
            Title = "修改 JNest 锁定密码";
            OldPasswordPanel.Visibility = Visibility.Visible;
            UpdateRemovalPlaceholders();
            Loaded += (_, _) => OldPasswordBox.Focus();
        }
        else
        {
            Loaded += (_, _) => NewPasswordBox.Focus();
        }
    }

    private void PasswordField_Changed(object sender, RoutedEventArgs e)
        => UpdateRemovalPlaceholders();

    private void UpdateRemovalPlaceholders()
    {
        if (NewPasswordPlaceholder is null || ConfirmPasswordPlaceholder is null)
            return;
        NewPasswordPlaceholder.Visibility =
            _changeExisting && NewPasswordBox.Password.Length == 0
                ? Visibility.Visible : Visibility.Collapsed;
        ConfirmPasswordPlaceholder.Visibility =
            _changeExisting && ConfirmPasswordBox.Password.Length == 0
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_isSubmitting) return;
        DialogResult = false;
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_isSubmitting) return;
        ErrorText.Text = "";
        var oldPassword = OldPasswordBox.Password;
        var first = NewPasswordBox.Password;
        var second = ConfirmPasswordBox.Password;

        // Both empty fields mean removal only in change-password mode.
        if (LockCredentialService.IsRemovalRequest(_changeExisting, first, second))
        {
            if (LockCredentialService.IsRateLimited())
            {
                ErrorText.Text = "尝试过于频繁，请稍后再试。";
                return;
            }

            _isSubmitting = true;
            SetFormInteractive(false);
            try
            {
                var verifyOutcome = await Task.Run(() => LockCredentialService.VerifyWithRateLimit(oldPassword));
                if (!IsLoaded) return;
                if (verifyOutcome != LockCredentialService.VerifyOutcome.Succeeded)
                {
                    ErrorText.Text = verifyOutcome switch
                    {
                        LockCredentialService.VerifyOutcome.CooldownTriggered => "密码错误次数过多，请 30 秒后重试。",
                        LockCredentialService.VerifyOutcome.RateLimited => "尝试过于频繁，请稍后再试。",
                        _ => "当前密码不正确。"
                    };
                    OldPasswordBox.Clear();
                    OldPasswordBox.Focus();
                    return;
                }

                SetFormInteractive(true);
                var confirm = new LockRemovalConfirmDialog { Owner = this };
                if (confirm.ShowDialog() != true)
                {
                    OldPasswordBox.Focus();
                    return;
                }

                SetFormInteractive(false);
                // Check the password again at the actual point of deletion.
                await Task.Run(() => LockCredentialService.RemovePassword(oldPassword));
                if (!IsLoaded) return;
                OldPasswordBox.Clear();
                NewPasswordBox.Clear();
                ConfirmPasswordBox.Clear();
                DialogResult = true;
            }
            catch (TimeoutException)
            {
                ErrorText.Text = "尝试过于频繁，请稍后再试。";
            }
            catch (UnauthorizedAccessException)
            {
                ErrorText.Text = "当前密码不正确。";
                OldPasswordBox.Clear();
                OldPasswordBox.Focus();
            }
            catch (Exception)
            {
                ErrorText.Text = "取消密码失败，请检查权限后重试。";
            }
            finally
            {
                _isSubmitting = false;
                SetFormInteractive(true);
            }
            return;
        }

        if (!string.Equals(first, second, StringComparison.Ordinal))
        {
            ErrorText.Text = "两次输入的密码不一致。";
            ConfirmPasswordBox.Clear();
            ConfirmPasswordBox.Focus();
            return;
        }
        if (first.Length < 6)
        {
            ErrorText.Text = "密码至少需要 6 位。";
            NewPasswordBox.Focus();
            return;
        }

        if (_changeExisting && LockCredentialService.IsRateLimited())
        {
            ErrorText.Text = "尝试过于频繁，请稍后再试。";
            return;
        }

        _isSubmitting = true;
        SetFormInteractive(false);
        try
        {
            await Task.Run(() =>
            {
                if (_changeExisting)
                    LockCredentialService.ChangePassword(oldPassword, first);
                else
                    LockCredentialService.SetPassword(first);
            });
            if (!IsLoaded) return;

            OldPasswordBox.Clear();
            NewPasswordBox.Clear();
            ConfirmPasswordBox.Clear();
            DialogResult = true;
        }
        catch (TimeoutException)
        {
            ErrorText.Text = "尝试过于频繁，请稍后再试。";
        }
        catch (UnauthorizedAccessException)
        {
            ErrorText.Text = LockCredentialService.IsRateLimited()
                ? "密码错误次数过多，请 30 秒后重试。"
                : "当前密码不正确。";
            OldPasswordBox.Clear();
            OldPasswordBox.Focus();
        }
        catch (Exception)
        {
            ErrorText.Text = "密码保存失败，请检查当前 Windows 用户目录是否可写。";
        }
        finally
        {
            _isSubmitting = false;
            SetFormInteractive(true);
        }
    }

    private void SetFormInteractive(bool enabled)
    {
        if (Content is UIElement root)
            root.IsEnabled = enabled;
    }
}
