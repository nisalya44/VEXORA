using System.Text;
using System.Text.Json;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

namespace Vexora.Tests;

public sealed class UrlVaultTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vexora-vault-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);     // our own temporary folder

    private const string PathToken = "http://tv.example/live/bob/hunter2/17.ts";
    private const string QueryToken = "https://tv.example/a.m3u8?token=SECRET123";
    private const string Rtsp = "rtsp://admin:pa55@10.0.0.2:554/cam";
    private static readonly string[] Secrets = { "hunter2", "SECRET123", "pa55" };

    // Stand-in for DPAPI: the first byte says which "Windows user" wrote the value.
    private static UrlVault Vault(byte user = 1) => new(
        b => b.Select(x => (byte)(x ^ 0x5A)).Prepend(user).ToArray(),
        b => b[0] == user ? b.Skip(1).Select(x => (byte)(x ^ 0x5A)).ToArray() : throw new InvalidOperationException("other user"));

    private string P(string name) => Path.Combine(_dir, name);

    private void NoSecretsOnDisk()
    {
        foreach (var file in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (var secret in Secrets) Assert.DoesNotContain(secret, text);
        }
    }

    [Theory]
    [InlineData(PathToken)]
    [InlineData(QueryToken)]
    [InlineData(Rtsp)]
    public void Addresses_round_trip_and_are_not_encrypted_twice(string url)
    {
        var vault = Vault();
        var stored = vault.Protect(url)!;
        Assert.StartsWith(ProtectedUrl.Prefix, stored);
        Assert.Equal(stored, vault.Protect(stored));
        Assert.Equal(url, Vault().Unprotect(stored));
    }

    [Theory]
    [InlineData("C:\\Videos\\a.mkv")]
    [InlineData("\\\\server\\share\\a.mkv")]
    [InlineData("file:///C:/a.mkv")]
    [InlineData("A title")]
    public void Local_values_are_unchanged(string value) => Assert.Equal(value, Vault().Protect(value));

    [Fact] public void Failed_protection_never_returns_plain_text()
    {
        var broken = new UrlVault(_ => throw new InvalidOperationException("no DPAPI"));
        Assert.Throws<InvalidOperationException>(() => broken.Protect(PathToken));
    }

    private static PlaylistState Playlists() => new()
    {
        Playlists = { new PlaylistData { Name = "Mine", Paths = { PathToken, "C:\\a.mkv", QueryToken }, Titles = new() { [PathToken] = "News" } } }
    };

    [Fact] public async Task Playlists_are_stored_encrypted_in_order_with_titles()
    {
        var store = new JsonLibraryStore(_dir, Vault());
        await store.SavePlaylistsAsync(Playlists());
        await store.SavePlaylistsAsync(Playlists());       // the second save creates the .bak
        NoSecretsOnDisk();
        var read = (await new JsonLibraryStore(_dir, Vault()).LoadPlaylistsAsync()).Playlists[0];
        Assert.Equal(new[] { PathToken, "C:\\a.mkv", QueryToken }, read.Paths);
        Assert.Equal("News", read.Titles![PathToken]);
    }

    [Fact] public async Task Legacy_files_and_backups_are_migrated_once()
    {
        var plain = JsonSerializer.Serialize(Playlists(), new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(P("playlists.json"), plain);
        File.WriteAllText(P("playlists.json.bak"), plain);
        var read = await new JsonLibraryStore(_dir, Vault()).LoadPlaylistsAsync();
        Assert.Equal(PathToken, read.Playlists[0].Paths[0]);
        NoSecretsOnDisk();
        var first = File.ReadAllText(P("playlists.json"));
        Vault().Migrate(P("playlists.json"));
        Assert.Equal(first, File.ReadAllText(P("playlists.json")));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact] public async Task Another_user_keeps_the_encrypted_value_through_a_save()
    {
        await new JsonLibraryStore(_dir, Vault(1)).SavePlaylistsAsync(Playlists());
        var other = new JsonLibraryStore(_dir, Vault(2));
        var state = await other.LoadPlaylistsAsync();
        Assert.True(ProtectedUrl.IsLocked(state.Playlists[0].Paths[0]));
        await other.SavePlaylistsAsync(state);
        var back = await new JsonLibraryStore(_dir, Vault(1)).LoadPlaylistsAsync();
        Assert.Equal(PathToken, back.Playlists[0].Paths[0]);
    }

    [Fact] public void A_damaged_entry_is_kept_and_the_others_still_open()
    {
        var vault = Vault();
        var json = JsonSerializer.Serialize(new[] { "vxp1:@@not-base64", vault.Protect(QueryToken)! });
        var read = JsonSerializer.Deserialize<string[]>(vault.Open(json))!;
        Assert.Equal(new[] { "vxp1:@@not-base64", QueryToken }, read);
    }

    [Fact] public void A_damaged_file_is_sealed_whole_not_deleted()
    {
        var damaged = "{ \"Paths\": [\"" + PathToken + "\"";
        File.WriteAllText(P("playlists.json"), damaged);
        Vault().Migrate(P("playlists.json"));
        NoSecretsOnDisk();
        var sealedFile = Assert.Single(Directory.GetFiles(_dir));
        Assert.EndsWith(".dpapi", sealedFile);
        var plain = File.ReadAllBytes(sealedFile).Skip(1).Select(x => (byte)(x ^ 0x5A)).ToArray();
        Assert.Equal(damaged, Encoding.UTF8.GetString(plain));
    }

    [Fact] public void A_failed_migration_leaves_the_file_alone()
    {
        var plain = JsonSerializer.Serialize(Playlists());
        File.WriteAllText(P("playlists.json"), plain);
        new UrlVault(_ => throw new InvalidOperationException()).Migrate(P("playlists.json"));
        Assert.Equal(plain, File.ReadAllText(P("playlists.json")));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact] public async Task Iptv_catalogue_keeps_user_data_and_hides_addresses()
    {
        var legacy = new
        {
            Version = 1,
            Playlists = new[] { new IptvPlaylist { Id = "p", Name = "TV", Channels = {
                new IptvChannel { Id = "c", Url = PathToken, Title = "News", CustomTitle = "Mine", IsFavorite = true, Tags = { "a" },
                                  TvgLogo = "http://tv.example/logo.png?token=SECRET123" } } } }
        };
        File.WriteAllText(P(IptvStore.FileName), JsonSerializer.Serialize(legacy));
        var store = new IptvStore(_dir, Vault());
        var c = (await store.SnapshotAsync())[0].Channels[0];
        Assert.Equal(PathToken, c.Url);
        Assert.Equal("Mine", c.CustomTitle);
        Assert.True(c.IsFavorite);
        Assert.Equal("c", c.Id);
        NoSecretsOnDisk();
    }

    [Fact] public async Task Guide_sources_are_stored_encrypted_and_stay_locked_elsewhere()
    {
        await new EpgStore(_dir, vault: Vault(1)).PutSourceAsync(null, "Guide", QueryToken, true, 0);
        NoSecretsOnDisk();
        var same = new EpgStore(_dir, vault: Vault(1));
        await same.LoadAsync();
        Assert.Equal(QueryToken, same.Sources[0].Location);
        var other = new EpgStore(_dir, vault: Vault(2));
        await other.LoadAsync();
        Assert.True(ProtectedUrl.IsLocked(other.Sources[0].Location));
        Assert.Equal(ProtectedUrl.LockedName, other.Sources[0].SafeLocation);
        Assert.Equal(ProtectedUrl.Help, other.Sources[0].LastResult);
    }

    [Fact] public async Task Concurrent_saves_leave_a_readable_file()
    {
        var store = new JsonLibraryStore(_dir, Vault());
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.SavePlaylistsAsync(Playlists()))));
        Assert.Equal(3, (await store.LoadPlaylistsAsync()).Playlists[0].Paths.Count);
        NoSecretsOnDisk();
    }

    [Fact] public void Export_keeps_full_addresses_and_leaves_locked_ones_out()
    {
        var text = M3u.Write(new[] { PathToken, QueryToken, ProtectedUrl.Prefix + "abc" });
        Assert.Contains(PathToken, text);
        Assert.Contains(QueryToken, text);
        Assert.DoesNotContain(ProtectedUrl.Prefix, text);
    }

    [Fact] public void Screen_names_hide_tokens_and_locked_values()
    {
        foreach (var url in new[] { PathToken, QueryToken, Rtsp, "http://tv.example/play/9f8a7b6c5d4e3f2a1b0c" })
        {
            var shown = MediaSource.DisplayName(url) + MediaSource.SafeLocation(url) + new IptvChannel { Url = url }.SafeUrl;
            foreach (var secret in Secrets.Append("9f8a7b6c")) Assert.DoesNotContain(secret, shown);
        }
        Assert.Equal(ProtectedUrl.LockedName, MediaSource.DisplayName(ProtectedUrl.Prefix + "ab/cd"));
    }

    [Fact] public void Real_dpapi_round_trips_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var stored = new UrlVault().Protect(PathToken)!;
        Assert.DoesNotContain("hunter2", stored);
        Assert.Equal(PathToken, new UrlVault().Unprotect(stored));
    }
}

public class LockedReimportTests
{
    [Fact] public void Reimporting_replaces_a_locked_channel_and_keeps_user_choices()
    {
        var cat = new IptvCatalog();
        var file = Path.GetFullPath("tv.m3u");
        IptvImportReport Import(string url) => cat.Import(file, "TV", new M3uParseResult(new() { new M3uEntry(url, "News", new IptvMeta(TvgId: "news")) }, 0, false), _ => true, DateTime.UtcNow);
        Import("http://tv.example/1.ts");
        var c = cat.Playlists[0].Channels[0];
        (c.Url, c.IsFavorite) = (ProtectedUrl.Prefix + "abc", true);
        Import("http://tv.example/2.ts");
        var after = Assert.Single(cat.Playlists[0].Channels);
        Assert.Equal("http://tv.example/2.ts", after.Url);
        Assert.True(after.IsFavorite);
    }
}
