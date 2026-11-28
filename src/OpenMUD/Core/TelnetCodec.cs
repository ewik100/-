using System.Text;
namespace OpenMUD.Core;

public sealed class TelnetCodec
{
    private const byte Iac=255, DONT=254, DO=253, WONT=252, WILL=251, SB=250, SE=240;
    private const byte Echo=1, Sga=3, Ttype=24, Naws=31, Gmcp=201;
    private enum State { Data, Iac, Option, SubOption, SubData, SubIac }
    private State _state;
    private byte _command, _subOption;
    private readonly List<byte> _subData = [];
    private readonly HashSet<byte> _localEnabled = [];
    private readonly HashSet<byte> _remoteEnabled = [];
    public bool ServerEcho => _remoteEnabled.Contains(Echo);

    public TelnetResult Process(ReadOnlySpan<byte> input)
    {
        var data = new List<byte>(input.Length);
        var replies = new List<byte>();
        var gmcp = new List<string>();
        foreach (var value in input)
        {
            switch (_state)
            {
                case State.Data:
                    if (value == Iac) _state = State.Iac; else data.Add(value);
                    break;
                case State.Iac:
                    if (value == Iac) { data.Add(Iac); _state = State.Data; }
                    else if (value is WILL or WONT or DO or DONT) { _command = value; _state = State.Option; }
                    else if (value == SB) { _state = State.SubOption; _subData.Clear(); }
                    else _state = State.Data;
                    break;
                case State.Option:
                    Negotiate(_command, value, replies); _state = State.Data;
                    break;
                case State.SubOption:
                    _subOption = value; _state = State.SubData;
                    break;
                case State.SubData:
                    if (value == Iac) _state = State.SubIac;
                    else if (_subData.Count < 8192) _subData.Add(value);
                    break;
                case State.SubIac:
                    if (value == SE)
                    {
                        if (_subOption == Gmcp) gmcp.Add(Encoding.UTF8.GetString(_subData.ToArray()));
                        _subData.Clear(); _state = State.Data;
                    }
                    else if (value == Iac) { if (_subData.Count < 8192) _subData.Add(Iac); _state = State.SubData; }
                    else _state = State.SubData;
                    break;
            }
        }
        return new TelnetResult(data.ToArray(), replies.ToArray(), gmcp);
    }

    private void Negotiate(byte command, byte option, List<byte> replies)
    {
        if (command == WILL)
        {
            if (option is Echo or Sga or Gmcp) { if (_remoteEnabled.Add(option)) Add(replies, DO, option); }
            else Add(replies, DONT, option);
        }
        else if (command == WONT) _remoteEnabled.Remove(option);
        else if (command == DO)
        {
            if (option is Ttype or Naws or Sga or Gmcp)
            {
                if (_localEnabled.Add(option))
                {
                    Add(replies, WILL, option);
                    if (option == Ttype) AddSub(replies, Ttype, Encoding.ASCII.GetBytes("\0xterm-256color"));
                    else if (option == Naws) AddSub(replies, Naws, [0,80,0,25]);
                    else if (option == Gmcp) AddSub(replies, Gmcp, Encoding.UTF8.GetBytes("Core.Hello {\"client\":\"OpenMUD\",\"version\":\"0.1.0\"}"));
                }
            }
            else Add(replies, WONT, option);
        }
        else if (command == DONT && _localEnabled.Remove(option)) Add(replies, WONT, option);
    }

    private static void Add(List<byte> target, byte command, byte option) { target.Add(Iac); target.Add(command); target.Add(option); }
    private static void AddSub(List<byte> target, byte option, byte[] payload)
    {
        target.Add(Iac); target.Add(SB); target.Add(option);
        foreach (var b in payload) { target.Add(b); if (b == Iac) target.Add(Iac); }
        target.Add(Iac); target.Add(SE);
    }
}
