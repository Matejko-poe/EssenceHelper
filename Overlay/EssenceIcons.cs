using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using ExileCore2;
using Newtonsoft.Json.Linq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace EssenceHelper;

/// <summary>
/// Essence icons for the hidden essences box and the released monster window. The icon link for each essence comes from NinjaPricer's
/// cached poe.ninja data (Plugins/Temp/NinjaPricer/poescoutdata/&lt;league&gt;/*.json, "name" + "image"). Each icon is
/// downloaded once in the background, saved as a png under the plugin's config folder, and loaded from there after. One that
/// fails is tried again after RetryMs.
/// </summary>
internal sealed class EssenceIcons(string cacheDirectory, string poescoutDirectory, Action<string> logError)
{
    private enum State { Loading, Ready, Failed }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private const long RetryMs = 60_000;

    // At: when it reached the state.
    private readonly Dictionary<string, (State State, long At)> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _failureLogged = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Name, Image<Rgba32> Image)> _loaded = new();
    private readonly ConcurrentQueue<string> _failed = new();
    private readonly object _linksLock = new();
    private Dictionary<string, string> _links;

    /// <summary>The texture to draw for the essence, or null while it loads or can't be had. Call from Render.</summary>
    public string Texture(Graphics graphics, string essence)
    {
        var now = Environment.TickCount64;
        while (_loaded.TryDequeue(out var loaded))
        {
            graphics.AddOrUpdateImage(TextureName(loaded.Name), loaded.Image);
            _states[loaded.Name] = (State.Ready, now);
        }

        while (_failed.TryDequeue(out var failed))
            _states[failed] = (State.Failed, now);

        if (_states.TryGetValue(essence, out var known) && (known.State != State.Failed || now - known.At < RetryMs))
            return known.State == State.Ready ? TextureName(essence) : null;

        _states[essence] = (State.Loading, now);
        Task.Run(() => Load(essence));
        return null;
    }

    private static string TextureName(string essence) => $"EssenceHelper/{essence}";

    private async Task Load(string essence)
    {
        try
        {
            var file = Path.Combine(cacheDirectory, string.Concat(essence.Split(Path.GetInvalidFileNameChars())) + ".png");
            var image = LoadSaved(file);
            if (image == null)
            {
                if (LinkOf(essence) is not { } link)
                    throw new InvalidOperationException("no icon link in NinjaPricer's data");

                var bytes = await Http.GetByteArrayAsync(link);
                image = Image.Load<Rgba32>(bytes);
                Directory.CreateDirectory(cacheDirectory);

                // Saved under another name first, so a save cut short never leaves a broken icon file.
                var partial = file + ".tmp";
                await image.SaveAsPngAsync(partial);
                File.Move(partial, file, overwrite: true);
            }

            _loaded.Enqueue((essence, image));
        }
        catch (Exception ex)
        {
            _failed.Enqueue(essence);
            if (_failureLogged.TryAdd(essence, true))
                logError($"no icon for {essence}: {ex.Message}");
        }
    }

    // The saved icon; null when there is none or the file is broken, so it is downloaded again.
    private static Image<Rgba32> LoadSaved(string file)
    {
        try
        {
            return File.Exists(file) ? Image.Load<Rgba32>(file) : null;
        }
        catch (ImageFormatException)
        {
            return null;
        }
    }

    // The essence's image link, from the newest league folder of NinjaPricer's cache. The links are kept until one is
    // missing: NinjaPricer may not have had its data yet when they were read.
    private string LinkOf(string essence)
    {
        lock (_linksLock)
        {
            if (_links?.GetValueOrDefault(essence) is { } known)
                return known;

            var links = new Dictionary<string, string>(StringComparer.Ordinal);
            var league = Directory.Exists(poescoutDirectory)
                ? new DirectoryInfo(poescoutDirectory).GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc).FirstOrDefault()
                : null;
            if (league != null)
            {
                foreach (var json in league.GetFiles("*.json"))
                {
                    try
                    {
                        foreach (var item in JToken.Parse(File.ReadAllText(json.FullName)).SelectTokens("$..[?(@.name && @.image)]"))
                        {
                            if (item.Value<string>("name") is { } name && name.Contains("Essence", StringComparison.Ordinal)
                                && item.Value<string>("image") is { } image && image.StartsWith("https://", StringComparison.Ordinal))
                                links.TryAdd(name, image);
                        }
                    }
                    catch
                    {
                        // A file that isn't the expected JSON just has no links.
                    }
                }
            }

            _links = links;
            return links.GetValueOrDefault(essence);
        }
    }
}
