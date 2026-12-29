using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dict = System.Collections.Generic.Dictionary<string, object>;

namespace MCDM;

public sealed record TorrentFile(int Id, string Path, long Length)
{
    public string Size => Fmt.Size(Length);
}

/// Bounded v1 bencode reader. File order defines aria2's one-based --select-file IDs.
/// Preserve the original bytes on disk, including fields we don't display.
public sealed class TorrentMetadata
{
    const int Limit = 16 * 1024 * 1024;
    readonly byte[] data;
    int pos, nodes;
    static readonly UTF8Encoding Strict = new(false, true);
    static InvalidDataException Invalid() => new(L.T("Invalid or unsupported torrent metadata."));

    TorrentMetadata(byte[] bytes) => data = bytes;

    public static byte[] Read(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw Invalid();
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > Limit) throw Invalid();
        var result = new byte[input.Length];
        input.ReadExactly(result);
        return result;
    }

    byte Peek => pos < data.Length ? data[pos] : throw Invalid();

    long Number(char terminator)
    {
        int start = pos;
        while (Peek != terminator && pos - start <= 20) pos++;
        if (Peek != terminator || !long.TryParse(data.AsSpan(start, pos - start),
              NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)) throw Invalid();
        pos++;
        return value;
    }

    byte[] Bytes()
    {
        if (Peek < '0' || Peek > '9') throw Invalid();
        long length = Number(':');
        if (length < 0 || length > data.Length - pos) throw Invalid();
        var bytes = data.AsSpan(pos, (int)length).ToArray();
        pos += bytes.Length;
        return bytes;
    }

    object Value(int depth)
    {
        if (depth > 48 || ++nodes > 200_000) throw Invalid();
        if (Peek == 'i') { pos++; return Number('e'); }
        if (Peek == 'l')
        {
            pos++;
            var list = new List<object>();
            while (Peek != 'e') list.Add(Value(depth + 1));
            pos++;
            return list;
        }
        if (Peek != 'd') return Bytes();
        pos++;
        var fields = new Dict(StringComparer.Ordinal);
        while (Peek != 'e')
        {
            // Unknown keys may contain binary data.
            var key = Encoding.Latin1.GetString(Bytes());
            if (!fields.TryAdd(key, Value(depth + 1))) throw Invalid();
        }
        pos++;
        return fields;
    }

    static string Component(object? value)
    {
        if (value is not byte[] bytes || bytes.Length > 1024) throw Invalid();
        var s = Strict.GetString(bytes);
        if (s.Length is 0 or > 255 || s.TrimEnd(' ', '.') != s || s.Any(char.IsControl)
            || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(s, @"^(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[0-9¹²³]) *(?:\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) throw Invalid();
        return s;
    }

    static long Length(Dict item)
    {
        if (item.GetValueOrDefault("length") is not long size || size < 0 ||
            item.ContainsKey("symlink path") ||
            (item.GetValueOrDefault("attr") is byte[] attrs && attrs.Contains((byte)'l'))) throw Invalid();
        return size;
    }

    static string PathOf(object? path)
    {
        if (path is not List<object> parts || parts.Count is 0 or > 128) throw Invalid();
        return string.Join('/', parts.Select(Component));
    }

    public static List<TorrentFile> Parse(byte[] bytes)
    {
        if (bytes.Length is 0 or > Limit) throw Invalid();
        var reader = new TorrentMetadata(bytes);
        if (reader.Value(0) is not Dict root || reader.pos != bytes.Length ||
            root.GetValueOrDefault("info") is not Dict info ||
            info.GetValueOrDefault("piece length") is not long pieceLength ||
            pieceLength is <= 0 or > int.MaxValue ||
            info.GetValueOrDefault("pieces") is not byte[] pieces) throw Invalid();

        string name = Component(info.GetValueOrDefault("name"));
        if (info.TryGetValue("name.utf-8", out var utfName) && Component(utfName) != name) throw Invalid();
        if (name.ToLowerInvariant() is ".metadata" or ".dht.dat" or ".dht6.dat" || name.EndsWith(".aria2", StringComparison.OrdinalIgnoreCase))
            throw Invalid();
        var files = new List<TorrentFile>();
        if (info.TryGetValue("files", out var entries))
        {
            if (entries is not List<object> list || list.Count is 0 or > 20000 || info.ContainsKey("length")) throw Invalid();
            foreach (var obj in list)
            {
                if (obj is not Dict file) throw Invalid();
                var relative = PathOf(file.GetValueOrDefault("path"));
                if (file.TryGetValue("path.utf-8", out var utfPath) && PathOf(utfPath) != relative) throw Invalid();
                if (name.Length + relative.Length > 4096) throw Invalid();
                files.Add(new(files.Count + 1, name + "/" + relative, Length(file)));
            }
        }
        else files.Add(new(1, name, Length(info)));

        var paths = files.Select(f => f.Path + "/").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        for (int i = 1; i < paths.Length; i++)
            if (paths[i].StartsWith(paths[i-1], StringComparison.OrdinalIgnoreCase)) throw Invalid();
        long total = 0;
        foreach (var file in files)
        {
            if (file.Length > long.MaxValue - total) throw Invalid();
            total += file.Length;
        }
        long count = total / pieceLength + (total % pieceLength == 0 ? 0 : 1);
        if (pieces.Length % 20 != 0 || pieces.Length / 20 != count) throw Invalid();
        return files;
    }
}
