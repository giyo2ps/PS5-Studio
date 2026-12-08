using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace PS5Studio;

internal sealed record MediaFile(string Category, string Name, string RemotePath, long? Size, DateTime? Modified, bool IsVideo)
{
    public string DisplayType => IsVideo ? "Video" : "Screenshot";
    public string DisplaySize => Size is long bytes ? FormatSize(bytes) : "—";
    public string DisplayModified => Modified?.ToString("yyyy-MM-dd HH:mm") ?? "—";
    private static string FormatSize(long size)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"]; double value = size; var unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1000; unit++; }
        return unit == 0 ? $"{value:0} B" : $"{value:0.0} {units[unit]}";
    }
}

// Minimal RFC 959 client: avoids optional FEAT/SYST/OPTS commands that some PS5 payloads reject.
internal sealed class FtpGallery(string host, int port)
{
    private static readonly string[] VideoExt = [".mp4", ".webm", ".mkv", ".mov", ".m4v"];
    private static readonly string[] ImageExt = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".jxr"];
    private const string PhotoRoot = "/user/av_contents/photo";
    private const string VideoRoot = "/user/av_contents/video";

    private sealed class Session : IAsyncDisposable
    {
        public TcpClient Client { get; } = new();
        public StreamReader Reader { get; private set; } = null!;
        public StreamWriter Writer { get; private set; } = null!;

        public async Task Open(string host, int port, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try { await Client.ConnectAsync(host, port, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("Timed out connecting to the PS5 FTP server."); }
            Client.ReceiveTimeout = 15000;
            Client.SendTimeout = 15000;
            var stream = Client.GetStream();
            Reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true);
            Writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, true) { NewLine = "\r\n", AutoFlush = true };
            (int Code, string Text) greeting;
            try { greeting = await Reply(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The PS5 FTP server did not send its greeting. Check that ftpsrv is running."); }
            if (greeting.Code / 100 != 2) throw new IOException($"FTP greeting: {greeting.Text}");
            var user = await Command("USER anonymous", ct);
            if (user.Code == 331) user = await Command("PASS ps5studio@", ct);
            if (user.Code / 100 != 2) throw new IOException($"FTP login refused: {user.Text}");
        }

        public async Task<(int Code, string Text)> Command(string command, CancellationToken ct)
        {
            if (command.Contains('\r') || command.Contains('\n')) throw new IOException("Invalid FTP command path.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                await Writer.WriteLineAsync(command.AsMemory(), timeout.Token);
                return await Reply(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException($"PS5 FTP server timed out after the {command.Split(' ')[0]} command.");
            }
        }

        public async Task<(int Code, string Text)> Reply(CancellationToken ct)
        {
            var line = await Reader.ReadLineAsync(ct) ?? throw new IOException("PS5 closed the FTP connection.");
            if (line.Length < 3 || !int.TryParse(line.AsSpan(0, 3), out var code)) throw new IOException($"Unexpected FTP response: {line}");
            var lines = new List<string> { line };
            if (line.Length > 3 && line[3] == '-')
            {
                var end = line[..3] + " ";
                while (true)
                {
                    var next = await Reader.ReadLineAsync(ct) ?? throw new IOException("Incomplete FTP response.");
                    lines.Add(next);
                    if (next.StartsWith(end, StringComparison.Ordinal)) break;
                }
            }
            return (code, string.Join("\n", lines));
        }

        public async Task<TcpClient> Passive(string originalHost, CancellationToken ct)
        {
            var response = await Command("PASV", ct);
            if (response.Code != 227) throw new IOException($"PS5 FTP passive mode failed: {response.Text}");
            var match = Regex.Match(response.Text, @"\((\d+),(\d+),(\d+),(\d+),(\d+),(\d+)\)");
            if (!match.Success) throw new IOException($"Unrecognized PASV response: {response.Text}");
            var parts = Enumerable.Range(1, 6).Select(i => int.Parse(match.Groups[i].Value)).ToArray();
            var dataHost = string.Join('.', parts.Take(4));
            if (dataHost == "0.0.0.0") dataHost = originalHost;
            var dataPort = parts[4] * 256 + parts[5];
            var data = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try { await data.ConnectAsync(dataHost, dataPort, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { data.Dispose(); throw new IOException("Timed out opening the FTP data connection."); }
            return data;
        }

        public async ValueTask DisposeAsync()
        {
            try { Writer?.Dispose(); Reader?.Dispose(); } catch { }
            Client.Dispose();
            await Task.CompletedTask;
        }
    }

    private async Task<Session> Connect(CancellationToken ct)
    {
        var s = new Session();
        try { await s.Open(host, port, ct); return s; }
        catch { await s.DisposeAsync(); throw; }
    }

    public async Task TestAsync(CancellationToken ct)
    {
        await using var s = await Connect(ct);
        var response = await s.Command("TYPE I", ct);
        if (response.Code / 100 != 2) throw new IOException($"FTP server rejected binary mode: {response.Text}");
    }

    public async Task<List<MediaFile>> ListAsync(Action<string> progress, CancellationToken ct)
    {
        var files = new List<MediaFile>();
        await Walk("Videos", VideoRoot, true, files, progress, ct);
        await Walk("Screenshots", PhotoRoot, false, files, progress, ct);
        return files.OrderByDescending(f => CaptureDate(f.Name) ?? f.Modified ?? DateTime.MinValue).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task Walk(string category, string folder, bool video, List<MediaFile> files, Action<string> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        progress($"Reading {folder}");
        List<string> lines;
        try
        {
            await using var s = await Connect(ct);
            var type = await s.Command("TYPE A", ct);
            if (type.Code / 100 != 2) throw new IOException(type.Text);
            using var data = await s.Passive(host, ct);
            var preliminary = await s.Command($"LIST {folder}", ct);
            if (preliminary.Code is not (125 or 150))
            {
                if (preliminary.Code is 550 or 450) return;
                throw new IOException($"FTP LIST failed: {preliminary.Text}");
            }
            using var reader = new StreamReader(data.GetStream(), Encoding.UTF8);
            var text = await reader.ReadToEndAsync(ct);
            data.Close();
            var complete = await s.Reply(ct);
            if (complete.Code / 100 != 2) throw new IOException($"FTP listing did not finish: {complete.Text}");
            lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).ToList();
        }
        catch (IOException ex) when (ex.Message.Contains("550", StringComparison.Ordinal)) { return; }

        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            if (!ParseList(line, out var isDir, out var name, out var size, out var modified) || name is "." or "..") continue;
            var path = folder.TrimEnd('/') + "/" + name;
            if (isDir) { await Walk(category, path, video, files, progress, ct); continue; }
            var ext = Path.GetExtension(name);
            if ((video && VideoExt.Contains(ext, StringComparer.OrdinalIgnoreCase)) || (!video && ImageExt.Contains(ext, StringComparer.OrdinalIgnoreCase)))
                files.Add(new MediaFile(category, name, path, size, CaptureDate(name) ?? modified, video));
        }
    }

    private static bool ParseList(string line, out bool isDir, out string name, out long? size, out DateTime? modified)
    {
        isDir = false; name = ""; size = null; modified = null;
        var m = Regex.Match(line, @"^(?<mode>[dl-])[rwxstST-]{9}\s+\d+\s+\S+\s+\S+\s+(?<size>\d+)\s+(?<month>\w{3})\s+(?<day>\d{1,2})\s+(?<when>\S+)\s+(?<name>.+)$");
        if (m.Success)
        {
            isDir = m.Groups["mode"].Value == "d"; name = m.Groups["name"].Value;
            if (long.TryParse(m.Groups["size"].Value, out var n)) size = n;
            if (DateTime.TryParseExact($"{m.Groups["month"].Value} {m.Groups["day"].Value} {m.Groups["when"].Value}", ["MMM d HH:mm", "MMM d yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt)) modified = dt;
            return true;
        }
        m = Regex.Match(line, @"^(?<date>\d{2}-\d{2}-\d{2,4})\s+(?<time>\d{1,2}:\d{2}[AP]M)\s+(?<kind><DIR>|\d+)\s+(?<name>.+)$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        isDir = m.Groups["kind"].Value.Equals("<DIR>", StringComparison.OrdinalIgnoreCase); name = m.Groups["name"].Value;
        if (!isDir && long.TryParse(m.Groups["kind"].Value, out var bytes)) size = bytes;
        if (DateTime.TryParse($"{m.Groups["date"].Value} {m.Groups["time"].Value}", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dos)) modified = dos;
        return true;
    }

    private static DateTime? CaptureDate(string filename)
    {
        var match = Regex.Match(filename, @"^(?<date>\d{8})[_-](?<time>\d{6})");
        return match.Success && DateTime.TryParseExact(match.Groups["date"].Value + match.Groups["time"].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var captured)
            ? captured : null;
    }

    public async Task DownloadAsync(MediaFile item, string destination, IProgress<long> progress, CancellationToken ct)
    {
        var folder = Path.Combine(destination, item.Category); Directory.CreateDirectory(folder);
        var stem = string.Join("_", Path.GetFileNameWithoutExtension(item.Name).Split(Path.GetInvalidFileNameChars()));
        if (string.IsNullOrWhiteSpace(stem)) stem = "media";
        var ext = Path.GetExtension(item.Name); var target = Path.Combine(folder, stem + ext);
        for (var i = 1; File.Exists(target); i++) target = Path.Combine(folder, $"{stem} ({i}){ext}");
        var temp = Path.Combine(folder, $".ps5studio-{Guid.NewGuid():N}.part");
        try
        {
            await using var s = await Connect(ct);
            var type = await s.Command("TYPE I", ct);
            if (type.Code / 100 != 2) throw new IOException($"FTP binary mode failed: {type.Text}");
            using var data = await s.Passive(host, ct);
            var reply = await s.Command($"RETR {item.RemotePath}", ct);
            if (reply.Code is not (125 or 150)) throw new IOException($"FTP download failed: {reply.Text}");
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 262144, true))
            {
                var buffer = new byte[262144]; long total = 0; int n;
                while ((n = await data.GetStream().ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), ct); total += n; progress.Report(total);
                }
                await output.FlushAsync(ct);
                if (item.Size is long expected && total != expected) throw new IOException($"Size check failed: expected {expected:N0} bytes, received {total:N0}.");
            }
            data.Close();
            var done = await s.Reply(ct);
            if (done.Code / 100 != 2) throw new IOException($"FTP transfer did not finish: {done.Text}");
            File.Move(temp, target);
        }
        catch { try { File.Delete(temp); } catch { } throw; }
    }
}

