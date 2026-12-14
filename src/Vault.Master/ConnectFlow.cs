using Vault.Library;

namespace Vault.Master;

/// <summary>What the Connect page asks the window to do after a command.</summary>
public enum ConnectAction
{
    None,
    /// <summary>This computer holds vaults: save master.json and start as a master.</summary>
    HoldVaults,
    /// <summary>Look for masters on the network (again).</summary>
    Discover,
    /// <summary>Pair with <see cref="ConnectFlow.Address"/> using <see cref="ConnectFlow.Code"/>.</summary>
    Pair,
    /// <summary>Stop being a client and use this computer's own vaults.</summary>
    UseOwnVaults,
    /// <summary>Leave the page (back to the hub).</summary>
    Leave,
}

public enum ConnectStep { Choose, Find, Address, Code, Pairing }

/// <summary>
/// The Connect page's steps (phase 104), with no screen: the first-start choice, the masters found on the network (or
/// typing an address), then the 6-digit code shown on the other computer's hub. A controller moves with the D-pad
/// (Up and Down change a code digit, Left and Right move between digits); a keyboard types the address and the code.
/// </summary>
public sealed class ConnectFlow(bool pairAgain = false)
{
    public const int CodeLength = 6;

    private readonly int[] _digits = new int[CodeLength];
    private int _codeLength;

    public bool PairAgain { get; } = pairAgain;
    public ConnectStep Step { get; private set; } = pairAgain ? ConnectStep.Find : ConnectStep.Choose;

    /// <summary>The selected row of the Choose and Find steps.</summary>
    public int Index { get; private set; }

    public IReadOnlyList<FoundServer> Found { get; private set; } = [];
    public bool Searching { get; private set; }

    /// <summary>The address to pair with (picked or typed).</summary>
    public string Address { get; private set; } = string.Empty;

    /// <summary>The server's name when it was picked from the list (for the Code step's title).</summary>
    public string? ServerName { get; private set; }

    /// <summary>The digit the controller changes in the Code step.</summary>
    public int Digit { get; private set; }

    public string Code => string.Concat(_digits.Take(_codeLength).Select(d => (char)('0' + d)));

    /// <summary>The last problem (a wrong code, no answer), shown under the step until the next try.</summary>
    public string? Error { get; set; }

    /// <summary>The rows of the Choose and Find steps.</summary>
    public IReadOnlyList<string> Rows => Step switch
    {
        ConnectStep.Choose => ["This computer holds vaults", "Connect to The Movie Vault on another computer"],
        ConnectStep.Find => [.. Found.Select(f => $"{f.Name}  ·  {f.Address}"), "Type an address", .. (PairAgain ? new[] { "Use this computer's own vaults instead" } : [])],
        _ => [],
    };

    /// <summary>
    /// The search for masters started (true) or ended with what answered. Exactly one master found while the list is
    /// shown: straight to its code (phase 121); Back still shows the list.
    /// </summary>
    public void Searched(bool searching, IReadOnlyList<FoundServer>? found = null)
    {
        Searching = searching;
        if (found is not null)
        {
            Found = found;
            Index = 0;
            if (found.Count == 1 && Step == ConnectStep.Find)
            {
                Address = found[0].Address;
                ServerName = found[0].Name;
                StartCode();
            }
        }
    }

    public ConnectAction Apply(NavCommand command)
    {
        switch (Step)
        {
            case ConnectStep.Choose:
                return command switch
                {
                    NavCommand.Up or NavCommand.Down => Move(command == NavCommand.Up ? -1 : 1),
                    NavCommand.Select when Index == 0 => ConnectAction.HoldVaults,
                    NavCommand.Select => GoFind(),
                    _ => ConnectAction.None,
                };
            case ConnectStep.Find:
                switch (command)
                {
                    case NavCommand.Up or NavCommand.Down:
                        return Move(command == NavCommand.Up ? -1 : 1);
                    case NavCommand.Y:
                        return ConnectAction.Discover;
                    case NavCommand.Back when PairAgain:
                        return ConnectAction.Leave;
                    case NavCommand.Back:
                        Step = ConnectStep.Choose;
                        Index = 1;
                        return ConnectAction.None;
                    case NavCommand.Select when Index < Found.Count:
                        Address = Found[Index].Address;
                        ServerName = Found[Index].Name;
                        StartCode();
                        return ConnectAction.None;
                    case NavCommand.Select when Index == Found.Count:
                        Step = ConnectStep.Address;
                        ServerName = null;
                        Error = null;
                        return ConnectAction.None;
                    case NavCommand.Select:
                        return ConnectAction.UseOwnVaults;
                    default:
                        return ConnectAction.None;
                }
            case ConnectStep.Address:
                if (command == NavCommand.Back)
                {
                    Step = ConnectStep.Find;
                    return ConnectAction.None;
                }
                if (command == NavCommand.Select && Address.Trim().Length > 0)
                    StartCode();
                return ConnectAction.None;
            case ConnectStep.Code:
                switch (command)
                {
                    case NavCommand.Back:
                        Step = ServerName is null ? ConnectStep.Address : ConnectStep.Find;
                        return ConnectAction.None;
                    case NavCommand.Left:
                        Digit = Math.Max(0, Digit - 1);
                        return ConnectAction.None;
                    case NavCommand.Right:
                        Digit = Math.Min(CodeLength - 1, Digit + 1);
                        return ConnectAction.None;
                    case NavCommand.Up or NavCommand.Down:
                        _digits[Digit] = (_digits[Digit] + (command == NavCommand.Up ? 1 : 9)) % 10;
                        _codeLength = Math.Max(_codeLength, Digit + 1);
                        return ConnectAction.None;
                    case NavCommand.Select when _codeLength == CodeLength:
                        Step = ConnectStep.Pairing;
                        Error = null;
                        return ConnectAction.Pair;
                    default:
                        return ConnectAction.None;
                }
            default:
                return ConnectAction.None;
        }
    }

    /// <summary>Typed text: the address, or digits of the code.</summary>
    public void Type(string text)
    {
        if (Step == ConnectStep.Address)
        {
            Address = (Address + text).Replace(" ", "").ToLowerInvariant();
            if (Address.Length > 100)
                Address = Address[..100];
        }
        else if (Step == ConnectStep.Code)
        {
            foreach (char c in text.Where(char.IsAsciiDigit))
            {
                if (_codeLength == CodeLength)
                    break;
                _digits[_codeLength++] = c - '0';
                Digit = Math.Min(CodeLength - 1, _codeLength);
            }
        }
    }

    /// <summary>Deletes the last character. False when there is nothing to delete.</summary>
    public bool Backspace()
    {
        if (Step == ConnectStep.Address && Address.Length > 0)
        {
            Address = Address[..^1];
            return true;
        }
        if (Step == ConnectStep.Code && _codeLength > 0)
        {
            _digits[--_codeLength] = 0;
            Digit = Math.Min(CodeLength - 1, _codeLength);
            return true;
        }
        return false;
    }

    /// <summary>Pairing failed: back to the code, with the reason.</summary>
    public void PairFailed(string error)
    {
        Step = ConnectStep.Code;
        Error = error;
        Array.Clear(_digits);
        _codeLength = 0;
        Digit = 0;
    }

    private ConnectAction Move(int delta)
    {
        Index = Math.Clamp(Index + delta, 0, Math.Max(0, Rows.Count - 1));
        return ConnectAction.None;
    }

    private ConnectAction GoFind()
    {
        Step = ConnectStep.Find;
        Index = 0;
        return ConnectAction.Discover;
    }

    private void StartCode()
    {
        Step = ConnectStep.Code;
        Array.Clear(_digits);
        _codeLength = 0;
        Digit = 0;
        Error = null;
    }
}
