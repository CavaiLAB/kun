using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kun.Identity.Server;

internal sealed record NativeButton(string Code, string Name);
internal sealed record NativeMenu(string Id, string Name, string Code, string Icon, string Description, NativeButton[] Buttons);
internal sealed record NativeApplication(int SchemaVersion, string Code, string Name, string Icon, string Color,
    string ClientId, bool Enabled, int Order, string Description, string[] Tags, string EntryRoute, NativeMenu[] Menus);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(NativeApplication))]
internal sealed partial class NativeApplicationJson : JsonSerializerContext;

/// <summary>只从发布包与管理员装配的清单读资源。应用开通状态和既有按钮标识始终以空间记录为准。</summary>
internal static partial class NativeApplications
{
    internal static IReadOnlyList<NativeApplication> All { get; } = Load();
    internal static bool Contains(string code) => All.Any(a => a.Code.Equals(code, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"^[a-z][a-z0-9._-]{1,63}\z")]
    private static partial Regex Identifier();

    private static NativeApplication[] Load()
    {
        var assembly = typeof(NativeApplications).Assembly;
        var manifests = new Dictionary<string, NativeApplication>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("NativeApp.", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            var app = JsonSerializer.Deserialize(stream, NativeApplicationJson.Default.NativeApplication)!;
            manifests.Add(app.Code, app);
        }

        var directory = Path.Combine(AppContext.BaseDirectory, "applications");
        if (Directory.Exists(directory))
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                using var stream = File.OpenRead(path);
                var app = JsonSerializer.Deserialize(stream, NativeApplicationJson.Default.NativeApplication)!;
                if (Path.GetFileNameWithoutExtension(path) != app.Code)
                    throw new InvalidDataException("应用清单文件名必须与应用编码一致。");
                manifests[app.Code] = app;
            }
        }
        return Validate(manifests.Values);
    }

    internal static NativeApplication[] Validate(IEnumerable<NativeApplication> applications)
    {
        var apps = applications.OrderBy(a => a.Order).ThenBy(a => a.Code, StringComparer.Ordinal).ToArray();
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mainSystem", "dsh_client" };
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            if (app.SchemaVersion != 1 || !Identifier().IsMatch(app.Code) || !codes.Add(app.Code) ||
                app.Code.Length > 48 || string.IsNullOrWhiteSpace(app.Name) || !app.Menus.Any(m => m.Id == app.EntryRoute))
                throw new InvalidDataException("应用清单的版本、标识或默认入口无效。");
            var actions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var menu in app.Menus)
            {
                if (!Identifier().IsMatch(menu.Id) || !routes.Add(menu.Id) || string.IsNullOrWhiteSpace(menu.Name) ||
                    !Identifier().IsMatch(menu.Code) || !actions.Add(menu.Code) ||
                    menu.Buttons.Any(b => !Identifier().IsMatch(b.Code) || !actions.Add(b.Code) || string.IsNullOrWhiteSpace(b.Name)))
                    throw new InvalidDataException("应用清单中的路由或权限点无效或重复。");
            }
        }
        return apps;
    }
}
