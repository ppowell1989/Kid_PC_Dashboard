using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Which games on his Steam account came as gifts, and which games Steam's Family View lets him play. Both are read from
/// Steam's own files and sent to the hub, which approves an accepted gift so it installs by itself (hub/app/gifts.py).
///
/// The licences are in userdata\&lt;account&gt;\config\licensecache: Steam's CMsgClientLicenseList (protobuf), scrambled with
/// Valve's old random number generator seeded with the account number, and a 4-byte checksum at the end. A licence names
/// a package; appcache\packageinfo.vdf says which apps a package holds. None of this is documented by Valve, so anything
/// unexpected means "nothing to report", never an error the kid sees.
/// </summary>
public sealed partial class SteamLicences(DeviceConfig cfg, ILogger<SteamLicences> log)
{
    private const long AccountBase = 76561197960265728;
    private const ulong PaidAsGift = 8;      // CMsgClientLicenseList.License.payment_method; family-shared ones are 1025
    private const int LogTailBytes = 512 * 1024;
    private static readonly TimeSpan Again = TimeSpan.FromMinutes(10);   // the hub may not have reached Steam's store the last time

    private string _sentFor = "";            // the files' times at the last report
    private DateTimeOffset _sentAt = DateTimeOffset.MinValue;
    private string _complained = "";

    private sealed record Gift(uint Package, long At, List<int> Apps);

    public async Task ReportAsync(HttpClient http, string? steamId, CancellationToken ct)
    {
        if (!long.TryParse(steamId, out var id64) || id64 <= AccountBase) return;
        var account = (uint)(id64 - AccountBase);
        var licences = Path.Combine(cfg.SteamPath, "userdata", account.ToString(), "config", "licensecache");
        var packages = Path.Combine(cfg.SteamPath, "appcache", "packageinfo.vdf");
        var parental = Path.Combine(cfg.SteamPath, "logs", "parental_log.txt");
        if (!File.Exists(licences) || !File.Exists(packages)) return;
        var stamp = string.Join("|", account, File.GetLastWriteTimeUtc(licences).Ticks, File.GetLastWriteTimeUtc(packages).Ticks, File.GetLastWriteTimeUtc(parental).Ticks);
        if (stamp == _sentFor && DateTimeOffset.Now - _sentAt < Again) return;
        (_sentFor, _sentAt) = (stamp, DateTimeOffset.Now);

        List<Gift> gifts;
        List<int>? allowed;
        try
        {
            gifts = Gifts(Read(licences), Read(packages), account);
            allowed = AllowedByFamilyView(parental, account);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or IndexOutOfRangeException or ArgumentException)
        {
            if (_complained != ex.Message) log.LogWarning("Steam's licence files: {Msg}", ex.Message);
            _complained = ex.Message;
            return;
        }
        try
        {
            var r = await http.PostAsJsonAsync("/api/device/steam", new
            {
                gifts = gifts.Select(g => new { package = g.Package, at = g.At, apps = g.Apps }),
                family_view = allowed,
            }, ct);
            if (!r.IsSuccessStatusCode) log.LogWarning("hub refused the Steam report: {Code}", (int)r.StatusCode);
        }
        // The hub asks Steam's store about each gift before it answers, which can take longer than we wait. It finishes
        // anyway, and a slow answer must not count as "hub unreachable" (that would start the offline clock).
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { log.LogInformation("Steam report: {Msg}", ex.Message); }
    }

    /// <summary>A copy of a file Steam may have open and be writing.</summary>
    private static byte[] Read(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    // ------------------------------------------------------------------ licences

    private static List<Gift> Gifts(byte[] cache, byte[] packageInfo, uint account)
    {
        if (cache.Length < 8) throw new InvalidDataException("licensecache is too short");
        var random = new ValveRandom((int)account);
        var plain = new byte[cache.Length];
        for (var i = 0; i < cache.Length; i++) plain[i] = (byte)(cache[i] ^ random.Next(32, 126));
        if (plain[0] != 0x08 || plain[1] != 0x01) throw new InvalidDataException("licensecache doesn't read as a licence list");

        var gifts = new Dictionary<uint, long>();
        foreach (var (field, _, licence) in Fields(plain.AsMemory(0, plain.Length - 4)))
        {
            if (field != 2) continue;
            uint package = 0; long at = 0; ulong paid = 0;
            foreach (var (f, number, _) in Fields(licence))
            {
                if (f == 1) package = (uint)number;
                else if (f == 2) at = (long)number;
                else if (f == 6) paid = number;
            }
            if (paid == PaidAsGift) gifts[package] = at;
        }
        if (gifts.Count == 0) return [];
        var apps = AppsByPackage(packageInfo);
        // A package Steam hasn't described yet is left out: its file changes when it has, and that sends a new report.
        return [.. gifts.Where(g => apps.ContainsKey(g.Key)).Select(g => new Gift(g.Key, g.Value, apps[g.Key]))];
    }

    /// <summary>The fields of one protobuf message: field number, its number (if it is one), its bytes (if it has them).</summary>
    private static List<(int Field, ulong Number, ReadOnlyMemory<byte> Bytes)> Fields(ReadOnlyMemory<byte> message)
    {
        var b = message.Span;
        var fields = new List<(int, ulong, ReadOnlyMemory<byte>)>();
        for (var p = 0; p < b.Length;)
        {
            var tag = Varint(b, ref p);
            ulong number = 0;
            ReadOnlyMemory<byte> bytes = default;
            switch (tag & 7)
            {
                case 0: number = Varint(b, ref p); break;
                case 1: number = BitConverter.ToUInt64(b.Slice(p, 8)); p += 8; break;
                case 5: number = BitConverter.ToUInt32(b.Slice(p, 4)); p += 4; break;
                case 2: var n = checked((int)Math.Min(Varint(b, ref p), int.MaxValue)); bytes = message.Slice(p, n); p += n; break;
                default: throw new InvalidDataException("licensecache has a field of an unknown kind");
            }
            fields.Add(((int)(tag >> 3), number, bytes));
        }
        return fields;
    }

    private static ulong Varint(ReadOnlySpan<byte> b, ref int p)
    {
        ulong v = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var c = b[p++];
            v |= (ulong)(c & 0x7f) << shift;
            if (c < 0x80) return v;
        }
        throw new InvalidDataException("licensecache has a number that doesn't end");
    }

    /// <summary>packageinfo.vdf: a header, then per package its id, hash (20), change number, token (8, since version 0x28)
    /// and its details as binary key-values, whose "appids" list is what we want. Ends with package 0xffffffff.</summary>
    private static Dictionary<uint, List<int>> AppsByPackage(byte[] b)
    {
        var magic = BitConverter.ToUInt32(b, 0);
        if (magic is not (0x06565527 or 0x06565528)) throw new InvalidDataException($"packageinfo.vdf has version {magic:x}");
        var found = new Dictionary<uint, List<int>>();
        for (var p = 8; ;)
        {
            var package = BitConverter.ToUInt32(b, p); p += 4;
            if (package == uint.MaxValue) return found;
            p += 20 + 4 + (magic == 0x06565528 ? 8 : 0);
            var apps = new List<int>();
            KeyValues(b, ref p, "", apps);
            found[package] = apps;
        }
    }

    private static void KeyValues(byte[] b, ref int p, string parent, List<int> apps)
    {
        while (true)
        {
            var type = b[p++];
            if (type == 8) return;
            var key = Text(b, ref p);
            switch (type)
            {
                case 0: KeyValues(b, ref p, key, apps); break;
                case 1: Text(b, ref p); break;
                case 2: if (parent == "appids") apps.Add(BitConverter.ToInt32(b, p)); p += 4; break;
                case 3 or 4 or 6: p += 4; break;
                case 7 or 10: p += 8; break;
                default: throw new InvalidDataException($"packageinfo.vdf has a value of type {type}");
            }
        }
    }

    private static string Text(byte[] b, ref int p)
    {
        var end = Array.IndexOf(b, (byte)0, p);
        if (end < 0) throw new InvalidDataException("packageinfo.vdf ends in the middle");
        var s = Encoding.UTF8.GetString(b, p, end - p);
        p = end + 1;
        return s;
    }

    /// <summary>The random numbers of Valve's Source engine (CUniformRandomStream), which Steam scrambles this file with.</summary>
    private sealed class ValveRandom(int seed)
    {
        private int _n = seed < 0 ? seed : -seed;
        private int _last;
        private readonly int[] _table = new int[32];

        private void Step()
        {
            var k = _n / 127773;
            _n = 16807 * (_n - k * 127773) - 2836 * k;
            if (_n < 0) _n += int.MaxValue;
        }

        private int Number()
        {
            if (_n <= 0 || _last == 0)
            {
                _n = -_n < 1 ? 1 : -_n;
                for (var j = 39; j >= 0; j--)
                {
                    Step();
                    if (j < 32) _table[j] = _n;
                }
                _last = _table[0];
            }
            Step();
            var i = _last / (1 + (int.MaxValue - 1) / 32);
            _last = _table[i];
            _table[i] = _n;
            return _last;
        }

        public int Next(int low, int high)
        {
            var range = (uint)(high - low + 1);
            var most = int.MaxValue - (0x80000000u % range);
            int n;
            do n = Number(); while (n > most);
            return low + (int)(n % range);
        }
    }

    // ------------------------------------------------------------------ Family View

    [GeneratedRegex(@"^\[[^\]]+\]\s+Account ID: (\d+)\s*$")]
    private static partial Regex AccountLine();

    [GeneratedRegex(@"^\[[^\]]+\]\s+(\d+) \(allowed\)\s*$")]
    private static partial Regex AllowedLine();

    /// <summary>The app ids Family View allows, from the last time Steam wrote its settings to its log. Null when it is off,
    /// allows everything it doesn't name, or hasn't been logged.</summary>
    private static List<int>? AllowedByFamilyView(string file, uint account)
    {
        if (!File.Exists(file)) return null;
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        s.Seek(-Math.Min(s.Length, LogTailBytes), SeekOrigin.End);
        using var r = new StreamReader(s, Encoding.UTF8);
        List<int>? allowed = null;
        bool his = false, on = false, blocksAll = false;
        while (r.ReadLine() is { } line)
        {
            if (AccountLine().Match(line) is { Success: true } a)
            {
                his = a.Groups[1].Value == account.ToString();
                if (his) { allowed = []; on = blocksAll = false; }
            }
            else if (!his) continue;
            else if (line.Contains("Enabled: true")) on = true;
            else if (line.Contains("(Block all games)")) blocksAll = true;
            else if (AllowedLine().Match(line) is { Success: true } g) allowed!.Add(int.Parse(g.Groups[1].Value));
        }
        return on && blocksAll ? allowed : null;
    }
}
