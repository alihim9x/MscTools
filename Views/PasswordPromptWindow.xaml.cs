using System;
using System.Windows;
using System.Windows.Input;

namespace ElementCoordinateExtractor.Views
{
    public partial class PasswordPromptWindow : Window
    {
        private const string RequiredPassword = "123";

        public PasswordPromptWindow()
        {
            InitializeComponent();
            Loaded += (s, e) =>
            {
                TxtPassword.Focus();
            };
        }

        private void TxtPassword_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                TryUnlock();
            }
        }

        private void BtnUnlock_Click(object sender, RoutedEventArgs e)
        {
            TryUnlock();
        }

        private void TryUnlock()
        {
            string entered = TxtPassword.Password ?? string.Empty;
            if (string.Equals(entered.Trim(), RequiredPassword, StringComparison.Ordinal))
            {
                DialogResult = true;
                Close();
            }
            else
            {
                TxtError.Text = "Mật khẩu không chính xác! Vui lòng thử lại.";
                TxtError.Visibility = Visibility.Visible;
                TxtPassword.SelectAll();
                TxtPassword.Focus();
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
