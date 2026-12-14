using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal static partial class IdentityFirstRun
{
    private sealed record DirectoriesInput(
        [property: JsonPropertyName("path")] string? Path = null,
        [property: JsonPropertyName("createName")] string? CreateName = null,
        [property: JsonPropertyName("setupKey")] string? SetupKey = null)
    {
        public override string ToString() => "SetupDirectoriesInput(redacted)";
    }

    private sealed record DirectoryPresetView(
        [property: JsonPropertyName("label")] string Label,
        [property: JsonPropertyName("path")] string Path);

    private sealed record DirectoryItemView(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("path")] string Path);

    private static async Task<IResult> Directories(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } denied) return denied;
        if (!await Pending(http).ConfigureAwait(false)) return KunResults.Error(new Error(PlatformErrors.Conflict));
        var access = Access(http);
        var body = await IdentityAccountEndpoints.Read<DirectoriesInput>(http).ConfigureAwait(false);
        if (body is null) return IdentityAccountEndpoints.BadInput();
        if (access == "installer" || (access == "key" && !await ValidKey(http, body.SetupKey).ConfigureAwait(false)))
            return KunResults.Error(new Error(PlatformErrors.AuthzDenied));

        var scope = DirectoryScope.From(http);
        var current = NormalizeDirectory(string.IsNullOrWhiteSpace(body.Path) ? scope.DefaultPath : body.Path);
        if (current is null || !scope.AllowedDirectory(current))
            return InvalidDirectory();

        try
        {
            // GET 不写盘。仅在已授权的首次选取时准备推荐目录，绝不在用户输入的缺失路径上代建父级。
            if (!scope.Restricted && !Directory.Exists(current) && current == scope.DefaultPath && body.CreateName is null)
                Directory.CreateDirectory(current);
            if (!Readable(current)) return InvalidDirectory();

            if (body.CreateName is not null)
            {
                var name = body.CreateName.Trim();
                if (name.Length is 0 or > 64 || name.IndexOfAny(['/', '\\', '\0']) >= 0 ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !VisibleName(name))
                    return InvalidDirectory("#/createName");
                var target = Path.Combine(current, name);
                if (!scope.AllowedDirectory(target)) return InvalidDirectory("#/createName");
                Directory.CreateDirectory(target);
                current = target;
            }

            if (!scope.AllowedDirectory(current)) return InvalidDirectory();
            var items = new List<DirectoryItemView>();
            foreach (var dir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(dir);
                if (!VisibleName(name) || !scope.AllowedDirectory(dir)) continue;
                items.Add(new DirectoryItemView(name, dir));
                if (items.Count == 200) break;
            }
            items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            var breadcrumbs = new List<DirectoryItemView>();
            for (var cursor = new DirectoryInfo(current); cursor is not null; cursor = cursor.Parent)
            {
                if (!scope.AllowedDirectory(cursor.FullName) || !Readable(cursor.FullName)) break;
                breadcrumbs.Add(new DirectoryItemView(cursor.Parent is null ? cursor.FullName : cursor.Name, cursor.FullName));
            }
            if (breadcrumbs.Count == 0) return InvalidDirectory();
            breadcrumbs.Reverse();
            return Results.Json(new
            {
                current,
                parent = breadcrumbs.Count > 1 ? breadcrumbs[^2].Path : null,
                breadcrumbs,
                defaultDataDirectory = scope.DefaultPath,
                presets = scope.BuildDirectoryPresets(),
                directories = items
            }, IdentityAccountEndpoints.JsonOptions);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return KunResults.Error(new Error(PlatformErrors.AuthzDenied));
        }
    }

    private static KunErrorResult InvalidDirectory(string pointer = "#/path") =>
        KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = pointer });

    private static bool VisibleName(string name) => name.Length > 0 && (!name.StartsWith('.') || name == ".jiangxin");

    private static string? NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0', StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(path) || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part is "." or "..")) return null;
        if (OperatingSystem.IsWindows() && (path[1] != ':' || path.AsSpan(2).Contains(':'))) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static bool Readable(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            _ = entries.MoveNext();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
    }

    private sealed record DirectoryScope(bool Restricted, List<DirectoryPresetView> Roots, string? DefaultPath, string Home)
    {
        private static readonly StringComparison Comparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal static DirectoryScope From(HttpContext http)
        {
            var bootstrap = http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Bootstrap");
            var restricted = bootstrap.GetChildren().Any(c => c.Key.Equals("DataRoots", StringComparison.OrdinalIgnoreCase));
            var roots = new List<DirectoryPresetView>();
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
            if (restricted)
            {
                // 即使配置为空或全部失效，也不能退回本机模式。兼容字符串数组和带名称的根。
                foreach (var entry in bootstrap.GetSection("DataRoots").GetChildren())
                {
                    var root = NormalizeDirectory(entry["Path"] ?? entry.Value);
                    if (root is null || !SafePath(root, root) || !Readable(root) || roots.Any(r => r.Path.Equals(root, Comparison))) continue;
                    var label = entry["Label"] ?? entry["Name"];
                    if (string.IsNullOrWhiteSpace(label)) label = roots.Count == 0 ? "默认数据目录" : new DirectoryInfo(root).Name;
                    roots.Add(new DirectoryPresetView(label, root));
                }
                return new(true, roots, roots.FirstOrDefault()?.Path, home);
            }

            var service = OperatingSystem.IsLinux() && (Environment.UserName == "root" || string.IsNullOrEmpty(home) ||
                home is "/" or "/nonexistent" || !Environment.UserInteractive ||
                Environment.GetEnvironmentVariable("INVOCATION_ID") is not null ||
                Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true");
            var recommended = bootstrap["DefaultDataDirectory"] ??
                (service ? "/var/lib/jiangxin/data" : Path.Combine(home, ".jiangxin", "data"));
            var path = NormalizeDirectory(recommended);
            return new(false, roots, path is not null && SafePath(path, null) ? path : null, home);
        }

        internal bool AllowsSelection(string path) =>
            NormalizeDirectory(path) is { } full && AllowedDirectory(full) && !File.Exists(full) &&
            (!Directory.Exists(full) || Readable(full));

        internal bool AllowedDirectory(string path) =>
            Restricted ? Roots.Any(root => Within(path, root.Path) && SafePath(path, root.Path)) : SafePath(path, null);

        private static bool Within(string path, string root) =>
            path.Equals(root, Comparison) || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, Comparison);

        private static bool SafePath(string path, string? root)
        {
            try
            {
                for (var cursor = new DirectoryInfo(path); cursor.Parent is not null; cursor = cursor.Parent)
                {
                    // 受信根的祖先也检查链接。macOS 自带的 /var 和 /tmp 指向 /private 下的同名目录。
                    if (cursor.Parent.Parent is null && !OperatingSystem.IsWindows() &&
                        (cursor.Name.Equals("proc", StringComparison.OrdinalIgnoreCase) ||
                         cursor.Name.Equals("sys", StringComparison.OrdinalIgnoreCase) ||
                         cursor.Name.Equals("dev", StringComparison.OrdinalIgnoreCase) ||
                         OperatingSystem.IsMacOS() && cursor.Name.Equals("System", StringComparison.OrdinalIgnoreCase))) return false;
                    if ((root is null || Within(cursor.FullName, root) && !cursor.FullName.Equals(root, Comparison)) &&
                        !VisibleName(cursor.Name)) return false;
                    if (cursor.LinkTarget is not null || cursor.Exists && cursor.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        if (!OperatingSystem.IsMacOS() || cursor.FullName is not ("/var" or "/tmp") ||
                            cursor.ResolveLinkTarget(true)?.FullName != "/private" + cursor.FullName) return false;
                    }
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        internal List<DirectoryPresetView> BuildDirectoryPresets()
        {
            if (Restricted) return Roots;
            var result = new List<DirectoryPresetView>();
            void Add(string label, string? path)
            {
                var full = NormalizeDirectory(path);
                if (full is null || result.Any(x => x.Path.Equals(full, Comparison)) ||
                    !AllowedDirectory(full) || !Readable(full)) return;
                result.Add(new(label, full));
            }
            Add("默认数据目录", DefaultPath);
            Add("用户主目录", Home);
            if (OperatingSystem.IsWindows())
            {
                foreach (var drive in DriveInfo.GetDrives())
                    if (drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady) Add(drive.Name, drive.Name);
            }
            else
            {
                Add("/data 数据盘", "/data");
                Add("/data/jiangxin", "/data/jiangxin");
                Add("/var/lib 系统数据", "/var/lib");
                Add("/opt 应用目录", "/opt");
                if (OperatingSystem.IsMacOS()) Add("/Volumes 挂载卷", "/Volumes");
            }
            return result;
        }
    }
}
