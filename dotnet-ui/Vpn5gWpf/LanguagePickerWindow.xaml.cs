using System.Windows;
using System.Windows.Controls;

namespace Vpn5gWpf;

// ---------------------------------------------------------------------------
// LanguagePickerWindow — first-launch language picker (Android 1.1.41
// parity). Shows once; the choice is saved by the caller.
// ---------------------------------------------------------------------------

public partial class LanguagePickerWindow : Window
{
    public string? SelectedLanguage { get; private set; }

    public LanguagePickerWindow()
    {
        InitializeComponent();
    }

    private void LanguageButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string code)
        {
            SelectedLanguage = code;
            DialogResult = true;
            Close();
        }
    }
}
