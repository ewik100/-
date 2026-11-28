namespace OpenMUD.Core;
public enum MudEventKind { Status, Message, Error, Connected, Disconnected, Gmcp }
public sealed record AnsiSegment(string Text, int? Rgb, bool Bold);
public sealed record MudEvent(MudEventKind Kind, string Text, IReadOnlyList<AnsiSegment>? Segments = null);
public sealed record ServerProfile(string Name, string Host, int Port);
public sealed record TelnetResult(byte[] Data, byte[] Replies, IReadOnlyList<string> GmcpMessages);
