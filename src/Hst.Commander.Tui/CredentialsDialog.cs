using Hst.Commander.Abstractions;
using Hst.Commander.Core;

namespace Hst.Commander.Tui;

/// <summary>
///     Modal dialog asking for the user name and password of a location that needs them, e.g. an SMB share, with the
///     reason above them. The password isn't shown. Also asks for a private key file when the
///     location supports it (e.g. SFTP). <see cref="Result" /> holds the credentials on OK or null on cancel.
/// </summary>
public sealed class CredentialsDialog : TuiDialog
{
    private readonly TextField _userNameField;
    private readonly TextField? _privateKeyField;
    private readonly TextField _passwordField;

    public CredentialsDialog(CredentialsRequest request, TuiPalette palette)
    {
        Title = "Enter credentials";
        Width = Dim.Percent(60);
        Height = request.SupportsPrivateKey ? 17 : 14;
        SetScheme(palette.DialogColorScheme);

        // up to 3 lines, e.g. why a bookmark's stored password wasn't used
        var messageLabel = new Label
        {
            X = 1, Y = 1, Width = Dim.Fill(1), Height = 3, HotKeySpecifier = (System.Text.Rune)0xffff,
            Text = request.Message
        };
        messageLabel.TextFormatter.WordWrap = true;
        var userNameLabel = new Label { X = 1, Y = 4, Text = "User name:" };
        _userNameField = new TextField { X = 1, Y = 5, Width = Dim.Fill(1), Text = request.UserName };
        var y = 7;
        if (request.SupportsPrivateKey)
        {
            var privateKeyLabel = new Label { X = 1, Y = y, Text = "Private key file (empty for none):" };
            _privateKeyField = new TextField
            {
                X = 1, Y = y + 1, Width = Dim.Fill(1), Text = request.PrivateKeyFile
            };
            Add(messageLabel, userNameLabel, _userNameField, privateKeyLabel, _privateKeyField);
            y += 3;
        }
        else
        {
            Add(messageLabel, userNameLabel, _userNameField);
        }

        var passwordLabel = new Label
        {
            X = 1, Y = y,
            Text = request.SupportsPrivateKey ? "Password, or passphrase of the private key:" : "Password:"
        };
        _passwordField = new TextField { X = 1, Y = y + 1, Width = Dim.Fill(1), Secret = true };

        var okButton = new Button { Text = "OK", IsDefault = true };
        okButton.Accepting += (_, e) =>
        {
            Result = VolumeConnector.CreateCredentials(_userNameField.Text, _passwordField.Text,
                _privateKeyField?.Text);
            e.Handled = true;
            TuiApp.App.RequestStop(this);
        };
        var cancelButton = new Button { Text = "Cancel" };
        cancelButton.Accepting += (_, e) =>
        {
            e.Handled = true;
            TuiApp.App.RequestStop(this);
        };

        Add(passwordLabel, _passwordField);
        AddButton(okButton);
        AddButton(cancelButton);

        // the password is entered next when the user name is known
        Initialized += (_, _) =>
            (request.UserName.Length > 0 ? _passwordField : _userNameField).SetFocus();
    }

    /// <summary>User name and password entered when OK was pressed, otherwise null.</summary>
    public new VolumeCredentials? Result { get; private set; }
}
