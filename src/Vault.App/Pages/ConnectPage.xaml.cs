using Vault.App.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Vault.Library;
using Vault.Master;

namespace Vault.App.Pages;

/// <summary>
/// Client mode's set-up (phase 104): the first-start choice ("This computer holds vaults" or "Connect to The Movie
/// Vault on another computer"), the masters found on the network or a typed address, then the 6-digit code from that
/// computer's hub (Menu on its hub shows it). Also shown when the server no longer knows this computer. The steps live
/// in <see cref="ConnectFlow"/>; this page draws them.
/// </summary>
public sealed partial class ConnectPage : Page, INavPage, ITextEntryPage
{
    /// <summary>The navigation parameter that opens the page on "pair again" (a string: WinUI passes only simple types).</summary>
    public const string PairAgain = "pair-again";

    private ConnectFlow _flow = new();
    private readonly TextBlock _eyebrow = Text(20, "VaultMutedBrush", spacing: 200);
    private readonly TextBlock _title = Text(52, "VaultTextBrush", bold: true);
    private readonly TextBlock _detail = Text(24, "VaultMutedBrush");
    private readonly StackPanel _rows = new() { Spacing = 10 };
    private readonly TextBlock _error = Text(22, "VaultTextBrush");
    private readonly TextBlock _hint = Text(20, "VaultMutedBrush");
    private bool _busy;

    public ConnectPage()
    {
        InitializeComponent();
        _error.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xF2, 0x9B, 0x7B));
        Host.Children.Add(new StackPanel
        {
            Width = 1100,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 22,
            Children = { _eyebrow, _title, _detail, _rows, _error, _hint },
        });
    }

    private static TextBlock Text(double size, string brush, bool bold = false, int spacing = 0) => new()
    {
        FontSize = size,
        FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        CharacterSpacing = spacing,
        Foreground = (Brush)Application.Current.Resources[brush],
        TextWrapping = TextWrapping.WrapWholeWords,
    };

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _flow = new ConnectFlow(pairAgain: e.Parameter as string == PairAgain);
        if (_flow.Step == ConnectStep.Find)
            _ = DiscoverAsync();
        Render();
    }

    public bool Handle(NavCommand command)
    {
        if (_busy)
            return true;
        ConnectAction action = _flow.Apply(command);
        switch (action)
        {
            case ConnectAction.HoldVaults:
                App.Master!.SaveSettings(); // master.json now exists: this computer is a master
                _ = MainWindow.Instance.StartMasterAsync();
                return true;
            case ConnectAction.Discover:
                _ = DiscoverAsync();
                break;
            case ConnectAction.Pair:
                _ = PairAsync();
                break;
            case ConnectAction.UseOwnVaults:
                App.Master!.Disconnect();
                ClientStartup.Disable();
                _ = MainWindow.Instance.StartMasterAsync();
                return true;
            case ConnectAction.Leave:
                return false; // the window goes back to the hub
            case ConnectAction.None when command == NavCommand.Back && _flow.Step == ConnectStep.Choose:
                return true; // nothing before the first-start choice
        }
        Render();
        return true;
    }

    public void TypeText(string text)
    {
        _flow.Type(text);
        Render();
    }

    public bool Backspace()
    {
        bool deleted = _flow.Backspace();
        Render();
        return deleted || _flow.Step is ConnectStep.Address or ConnectStep.Code; // Backspace on an empty field stays
    }

    private async Task DiscoverAsync()
    {
        _flow.Searched(true);
        Render();
        IReadOnlyList<FoundServer> found = await RemoteMaster.FindAsync();
        _flow.Searched(false, found);
        Render();
    }

    private async Task PairAsync()
    {
        _busy = true;
        Render();
        string name = App.Master!.Settings.DisplayName;
        RemoteMaster.PairResult result = await RemoteMaster.PairAsync(_flow.Address, _flow.Code, name, ClientStartup.ComputerModel());
        _busy = false;
        if (result.Server is not { } server)
        {
            _flow.PairFailed(result.Error ?? "Pairing failed.");
            Render();
            return;
        }
        App.Master.Connect(server);
        ClientStartup.Enable(App.Master.Paths.Root); // starts by itself at sign-in from now on
        MainWindow.Instance.ShowToast($"Connected to {server.Name}");
        await MainWindow.Instance.StartMasterAsync();
    }

    private void Render()
    {
        _rows.Children.Clear();
        _error.Text = _flow.Error ?? "";
        _error.Visibility = _flow.Error is null ? Visibility.Collapsed : Visibility.Visible;
        switch (_flow.Step)
        {
            case ConnectStep.Choose:
                _eyebrow.Text = "THE MOVIE VAULT";
                _title.Text = "Where are your vaults?";
                _detail.Text = "Hold them here, on drives plugged into this computer, or show the vaults of another computer " +
                    "in your home that runs The Movie Vault.";
                AddRows();
                _hint.Text = "Up and Down pick, A chooses.";
                break;
            case ConnectStep.Find:
                _eyebrow.Text = _flow.PairAgain ? "PAIR AGAIN" : "CONNECT";
                _title.Text = _flow.PairAgain
                    ? $"{MasterWords.ServerName(App.Master!) ?? "The other computer"} no longer knows this computer"
                    : "Pick the computer with your vaults";
                _detail.Text = _flow.Searching
                    ? "Looking for The Movie Vault on this network…"
                    : _flow.Found.Count == 0
                        ? "None answered. Check that the other computer runs The Movie Vault and is on this network, or type its address."
                        : "These answered on this network.";
                AddRows();
                _hint.Text = "A chooses, Y looks again, B goes back.";
                break;
            case ConnectStep.Address:
                _eyebrow.Text = "CONNECT";
                _title.Text = "Type the other computer's address";
                _detail.Text = "Its name or IP address, such as 192.168.1.20 (port 8766 unless you give another).";
                _rows.Children.Add(Field(_flow.Address.Length > 0 ? _flow.Address + "▏" : "▏", true));
                _hint.Text = "Type on the keyboard, Enter goes on, Esc goes back.";
                break;
            case ConnectStep.Code or ConnectStep.Pairing:
                _eyebrow.Text = "CONNECT";
                _title.Text = $"Enter the code from {_flow.ServerName ?? _flow.Address}";
                _detail.Text = "On that computer, press Menu on the hub: the pairing code is on the panel that opens.";
                var digits = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
                string code = _flow.Code;
                for (int i = 0; i < ConnectFlow.CodeLength; i++)
                {
                    var box = Field(i < code.Length ? code[i].ToString() : "·", i == _flow.Digit && _flow.Step == ConnectStep.Code);
                    box.Width = 84;
                    ((TextBlock)box.Child).HorizontalAlignment = HorizontalAlignment.Center;
                    digits.Children.Add(box);
                }
                _rows.Children.Add(digits);
                _hint.Text = _flow.Step == ConnectStep.Pairing || _busy
                    ? "Pairing…"
                    : "Type the digits, or Up and Down change one and Left and Right move. A pairs, B goes back.";
                break;
        }
    }

    private void AddRows()
    {
        IReadOnlyList<string> rows = _flow.Rows;
        for (int i = 0; i < rows.Count; i++)
            _rows.Children.Add(Field(rows[i], i == _flow.Index));
    }

    private static Border Field(string text, bool selected) => new()
    {
        Padding = new Thickness(26, 16, 26, 16),
        CornerRadius = new CornerRadius(16),
        BorderThickness = new Thickness(2),
        BorderBrush = selected ? (Brush)Application.Current.Resources["VaultGlowBrush"] : new SolidColorBrush(Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
        Background = new SolidColorBrush(selected ? Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 28,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = (Brush)Application.Current.Resources[selected ? "VaultTextBrush" : "VaultMutedBrush"],
        },
    };

    public string Describe() =>
        $"connect {_flow.Step} row {_flow.Index} [{string.Join(" | ", _flow.Rows)}] address \"{_flow.Address}\" code \"{_flow.Code}\"" +
        (_flow.Searching ? " searching" : "") + (_busy ? " pairing" : "") + (_flow.Error is { } e ? $" error \"{e}\"" : "");
}
