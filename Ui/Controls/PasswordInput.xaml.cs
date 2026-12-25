using System.Windows;
using System.Windows.Controls;
using System.Reflection;
using _1RM.Service;
using Stylet;

namespace _1RM.Controls
{
    /// <summary>
    /// PasswordInput.xaml 的交互逻辑
    /// </summary>
    public partial class PasswordInput : UserControl
    {
        public PasswordInput()
        {
            InitializeComponent();
            CipherTextBox.PasswordChanged += PasswordBox_PasswordChanged;
            PlainTextBox.TextChanged += PlainTextBoxOnPlainTextBoxChanged;
            PlainTextBox.Visibility = Visibility.Collapsed;
        }

        public static readonly DependencyProperty PasswordProperty =
            DependencyProperty.Register("Password", typeof(string), typeof(PasswordInput),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, new PropertyChangedCallback(OnServerDataChanged)));

        public new void Focus()
        {
            // only the visible box can take focus - a collapsed element silently ignores it
            if (PlainTextBox.Visibility == Visibility.Visible)
                PlainTextBox.Focus();
            else
                CipherTextBox.Focus();
        }

        private static void OnServerDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is PasswordInput p && e.NewValue is string s && p.CipherTextBox.Password != s)
            {
                p.CipherTextBox.PasswordChanged -= p.PasswordBox_PasswordChanged;
                p.PlainTextBox.TextChanged -= p.PlainTextBoxOnPlainTextBoxChanged;
                p.PlainTextBox.Text = s;
                p.CipherTextBox.Password = s;
                p.CipherTextBox.PasswordChanged += p.PasswordBox_PasswordChanged;
                p.PlainTextBox.TextChanged += p.PlainTextBoxOnPlainTextBoxChanged;
            }
        }
        public string Password
        {
            get => (string)GetValue(PasswordProperty);
            set => SetValue(PasswordProperty, value);
        }

        private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            PlainTextBox.TextChanged -= PlainTextBoxOnPlainTextBoxChanged;
            PlainTextBox.Text = CipherTextBox.Password;
            PlainTextBox.TextChanged += PlainTextBoxOnPlainTextBoxChanged;
            Password = CipherTextBox.Password;
        }

        private void PlainTextBoxOnPlainTextBoxChanged(object sender, TextChangedEventArgs e)
        {
            CipherTextBox.PasswordChanged -= PasswordBox_PasswordChanged;
            CipherTextBox.Password = PlainTextBox.Text;
            CipherTextBox.PasswordChanged += PasswordBox_PasswordChanged;
            Password = CipherTextBox.Password;
        }

        private void ToggleButton_Checked(object sender, RoutedEventArgs e)
        {
            SecondaryVerificationHelper.VerifyAsyncUiCallBack(b =>
                {
                    Execute.OnUIThreadSync(() =>
                    {
                        if (sender is not CheckBox cb)
                            return;

                        if (b != true || cb.IsChecked != true)
                        {
                            // verification failed/cancelled, or the user already re-locked the
                            // box while the credential prompt was open - stay masked.
                            cb.IsChecked = false;
                            return;
                        }

                        // resync right before revealing: both boxes are stacked over each other,
                        // so any drift shows as plaintext mixed with bullets.
                        PlainTextBox.TextChanged -= PlainTextBoxOnPlainTextBoxChanged;
                        PlainTextBox.Text = CipherTextBox.Password;
                        PlainTextBox.TextChanged += PlainTextBoxOnPlainTextBoxChanged;

                        // the glass theme fills inputs with a 95%-transparent brush, so an opaque
                        // overlap is impossible - pull the cipher box out of the tree entirely
                        // instead of painting over it.
                        CipherTextBox.Visibility = Visibility.Collapsed;
                        PlainTextBox.Visibility = Visibility.Visible;
                        PlainTextBox.Focus();
                        PlainTextBox.CaretIndex = PlainTextBox.Text.Length;
                    });
                });
        }
        private void SetSelection(PasswordBox passwordBox, int start, int length = 0)
        {
            if (start < 0) start = 0;
            if (length < 0) length = 0;
            passwordBox.GetType().GetMethod("Select", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(passwordBox, new object[] { start, length });
        }
        private void ToggleButton_Unchecked(object sender, RoutedEventArgs e)
        {
            // make sure the masked box carries whatever was typed while revealed
            if (CipherTextBox.Password != PlainTextBox.Text)
            {
                CipherTextBox.PasswordChanged -= PasswordBox_PasswordChanged;
                CipherTextBox.Password = PlainTextBox.Text;
                CipherTextBox.PasswordChanged += PasswordBox_PasswordChanged;
            }
            CipherTextBox.Visibility = Visibility.Visible;
            CipherTextBox.Focus();
            SetSelection(CipherTextBox, CipherTextBox.Password.Length);
            PlainTextBox.Visibility = Visibility.Collapsed;
        }




        public int CaretIndex
        {
            set
            {
                PlainTextBox.CaretIndex = value;
                SetSelection(CipherTextBox, value);
            }
        }
    }
}
