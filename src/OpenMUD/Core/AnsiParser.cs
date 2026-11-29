using System.Globalization;
using System.Text;
namespace OpenMUD.Core;

public sealed class AnsiParser
{
    private const int MaxSegmentsPerPacket = 512;
    private readonly StringBuilder _plain = new();
    private readonly StringBuilder _escape = new();
    private bool _insideEscape;
    private int? _rgb;
    private bool _bold;
    private static readonly int[] Palette = [0x000000,0xCD3131,0x0DBC79,0xE5E510,0x2472C8,0xBC3FBC,0x11A8CD,0xE5E5E5,0x666666,0xF14C4C,0x23D18B,0xF5F543,0x3B8EEA,0xD670D6,0x29B8DB,0xFFFFFF];

    public IReadOnlyList<AnsiSegment> Feed(string input)
    {
        var result = new List<AnsiSegment>();
        foreach (var ch in input)
        {
            if (_insideEscape)
            {
                _escape.Append(ch);
                if (_escape.Length > 128)
                {
                    // Ignore a malformed or unterminated escape sequence rather
                    // than retaining unbounded data from a remote server.
                    _insideEscape = false;
                    _escape.Clear();
                    continue;
                }
                if (_escape.Length == 2 && ch != '[') { _insideEscape = false; _escape.Clear(); continue; }
                if (_escape.Length >= 3 && ch is >= '@' and <= '~')
                {
                    if (ch == 'm') ApplySgr(_escape.ToString());
                    _insideEscape = false;
                    _escape.Clear();
                }
                continue;
            }
            if (ch == '\u001b') { Flush(result); _insideEscape = true; _escape.Clear(); _escape.Append(ch); }
            else if (ch == '\0' || ch == '\a') continue;
            else _plain.Append(ch);
        }
        Flush(result);
        return result;
    }

    private void Flush(List<AnsiSegment> result)
    {
        if (_plain.Length == 0) return;
        var text = _plain.ToString();
        if (result.Count < MaxSegmentsPerPacket)
        {
            result.Add(new AnsiSegment(text, _rgb, _bold));
        }
        else
        {
            // Preserve all text while limiting the number of WPF runs and
            // segment objects created by adversarial ANSI-heavy packets.
            var last = result[^1];
            result[^1] = new AnsiSegment(last.Text + text, last.Rgb, last.Bold);
        }
        _plain.Clear();
    }

    private void ApplySgr(string sequence)
    {
        var body = sequence.Length > 3 ? sequence[2..^1] : "";
        var codes = body.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
        if (codes.Length == 0) codes = [0];
        for (var i = 0; i < codes.Length; i++)
        {
            var code = codes[i];
            if (code == 0) { _rgb = null; _bold = false; }
            else if (code == 1) _bold = true;
            else if (code == 22) _bold = false;
            else if (code == 39) _rgb = null;
            else if (code is >= 30 and <= 37) _rgb = Palette[code - 30];
            else if (code is >= 90 and <= 97) _rgb = Palette[code - 90 + 8];
            else if (code == 38 && i + 2 < codes.Length && codes[i + 1] == 5)
            {
                _rgb = XtermColor(Math.Clamp(codes[i + 2], 0, 255)); i += 2;
            }
            else if (code == 38 && i + 4 < codes.Length && codes[i + 1] == 2)
            {
                _rgb = (Math.Clamp(codes[i + 2],0,255) << 16) | (Math.Clamp(codes[i + 3],0,255) << 8) | Math.Clamp(codes[i + 4],0,255);
                i += 4;
            }
        }
    }

    private static int XtermColor(int index)
    {
        if (index < 16) return Palette[index];
        if (index >= 232) { var gray = 8 + (index - 232) * 10; return (gray << 16) | (gray << 8) | gray; }
        var cube = index - 16;
        var r = cube / 36; var g = (cube % 36) / 6; var b = cube % 6;
        static int Value(int n) => n == 0 ? 0 : 55 + n * 40;
        return (Value(r) << 16) | (Value(g) << 8) | Value(b);
    }
}
