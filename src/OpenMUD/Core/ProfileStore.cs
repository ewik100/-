using System.IO;
using System.Text.Json;
namespace OpenMUD.Core;

public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    public static string AppDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenMUD");
    private static string ProfilePath => Path.Combine(AppDirectory, "profiles.json");

    public async Task<List<ServerProfile>> LoadAsync(CancellationToken token = default)
    {
        try
        {
            if (!File.Exists(ProfilePath)) return [];
            await using var stream = File.OpenRead(ProfilePath);
            return await JsonSerializer.DeserializeAsync<List<ServerProfile>>(stream, Options, token) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public async Task SaveAsync(IEnumerable<ServerProfile> profiles, CancellationToken token = default)
    {
        Directory.CreateDirectory(AppDirectory);
        var temp = ProfilePath + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
        {
            await JsonSerializer.SerializeAsync(stream, profiles, Options, token);
            await stream.FlushAsync(token);
        }
        File.Move(temp, ProfilePath, true);
    }
}
