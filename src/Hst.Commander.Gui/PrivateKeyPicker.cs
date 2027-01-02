using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Hst.Commander.Gui;

/// <summary>Lets the user choose a private key file for a text box with the file dialog, starting in "~/.ssh".</summary>
internal static class PrivateKeyPicker
{
    /// <summary>Opens the file dialog when a button is clicked and puts the path of the file chosen in a text box.</summary>
    public static void Attach(Window window, Button button, TextBox textBox) =>
        button.Click += async (_, _) =>
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose private key",
                SuggestedStartLocation = Directory.Exists(directory)
                    ? await window.StorageProvider.TryGetFolderFromPathAsync(directory)
                    : null
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            {
                textBox.Text = path;
            }

            textBox.Focus();
        };

    /// <summary>
    ///     Shows in the password text box that the password is the passphrase of the private key while one is entered.
    /// </summary>
    public static void ShowPasswordHint(TextBox privateKeyTextBox, Control privateKeyPanel, TextBox passwordTextBox)
    {
        void Update() => passwordTextBox.PlaceholderText =
            privateKeyPanel is { IsVisible: true, IsEnabled: true } && !string.IsNullOrWhiteSpace(privateKeyTextBox.Text)
                ? "Passphrase of the private key, if any"
                : string.Empty;

        privateKeyTextBox.TextChanged += (_, _) => Update();
        privateKeyPanel.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Visual.IsVisibleProperty ||
                e.Property == Avalonia.Input.InputElement.IsEnabledProperty)
            {
                Update();
            }
        };
        Update();
    }
}
