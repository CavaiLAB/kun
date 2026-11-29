using System.Text.Json;
using Kun.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed class IntegrationStore(IDataService data, DeploymentChannels deployment, IDataProtectionProvider protection)
{
    internal async Task<(long Revision, DeliveryDocument Document)> ReadAsync(CancellationToken ct)
    {
        await using var session = await data.OpenAsync<IdentityDbContext>(ct).ConfigureAwait(false);
        var row = await session.Context.DeliveryConfig.AsNoTracking().SingleAsync(x => x.Id == 1, ct).ConfigureAwait(false);
        return (row.Revision, row.Revision == 0 ? deployment.Initial() : JsonSerializer.Deserialize<DeliveryDocument>(row.Document)!);
    }

    internal IReadOnlyList<DeliveryConnection> Connections(DeliveryDocument doc) => [.. deployment.Connections(), .. doc.Connections];

    internal async Task<object> ViewAsync(CancellationToken ct)
    {
        var (revision, doc) = await ReadAsync(ct).ConfigureAwait(false);
        return new { revision, connections = Connections(doc).Select(c => new { c.Id, c.Kind, c.Name, c.Usage, c.Purpose, c.Host, c.Port, c.Security, c.Sender, c.Username, fromDeployment = DeliveryDocument.FromDeployment(c.Id) }), doc.Templates, doc.Routes };
    }

    internal async Task EditAsync(long revision, Action<DeliveryDocument> edit, CancellationToken ct)
    {
        var (current, doc) = await ReadAsync(ct).ConfigureAwait(false);
        if (current != revision) throw DeliveryDocument.Conflict("revision");
        edit(doc);
        var serialized = JsonSerializer.Serialize(doc);
        await using var session = await data.OpenAsync<IdentityDbContext>(ct).ConfigureAwait(false);
        var changed = await session.Context.DeliveryConfig.Where(x => x.Id == 1 && x.Revision == current)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Document, serialized).SetProperty(x => x.Revision, current + 1), ct).ConfigureAwait(false);
        if (changed != 1) throw DeliveryDocument.Conflict("revision");
    }

    internal void SaveConnection(DeliveryDocument doc, Guid id, ConnectionInput input)
    {
        var c = input.Connection;
        if (c is null || id != c.Id) throw DeliveryDocument.Invalid("connection");
        DeliveryDocument.Check(c);
        var old = doc.Connections.Find(x => x.Id == id);
        if (old is null && doc.Connections.Count >= 128) throw DeliveryDocument.Invalid("limit");
        if (old is not null && (old.Usage != c.Usage || old.Kind != c.Kind) && doc.Templates.Any(t => t.ConnectionId == id))
            throw DeliveryDocument.Conflict("connectionInUse");
        if (doc.Connections.Any(x => x.Id != id && x.Name.Equals(c.Name.Trim(), StringComparison.OrdinalIgnoreCase))) throw DeliveryDocument.Conflict("name");
        var rotate = !string.IsNullOrEmpty(input.Secret) || !string.IsNullOrEmpty(input.AccessId);
        if (rotate)
        {
            if (string.IsNullOrEmpty(input.Secret) || input.Secret.Length > 2048 || c.Kind != "smtp" && !DeliveryDocument.Label(input.AccessId, 256)) throw DeliveryDocument.Invalid("credentials");
            var value = new DeliveryCredentials(c.Kind == "smtp" ? null : input.AccessId, input.Secret);
            doc.Credentials[id] = Protector(id).Protect(JsonSerializer.Serialize(value));
        }
        else if (old is null || old.Kind != c.Kind || c.Kind == "smtp" &&
            (old.Host != c.Host || old.Port != c.Port || old.Username != c.Username || old.Security != c.Security)) throw DeliveryDocument.Invalid("credentials");
        doc.Connections.RemoveAll(x => x.Id == id);
        doc.Connections.Add(c with { Name = c.Name.Trim() });
    }

    internal void SaveTemplate(DeliveryDocument doc, Guid id, DeliveryTemplate t)
    {
        if (t is null || t.Id != id) throw DeliveryDocument.Invalid("template");
        DeliveryDocument.Check(t, Connections(doc).FirstOrDefault(c => c.Id == t.ConnectionId));
        if (doc.Routes.Any(r => r.Value == id && !r.Key.StartsWith(t.Channel + "-", StringComparison.Ordinal))) throw DeliveryDocument.Conflict("templateInUse");
        if (doc.Templates.All(x => x.Id != id) && doc.Templates.Count >= 256) throw DeliveryDocument.Invalid("limit");
        doc.Templates.RemoveAll(x => x.Id == id);
        doc.Templates.Add(t);
    }

    internal void Bind(DeliveryDocument doc, string scene, Guid? id)
    {
        if (!DeliveryDocument.Scenes.Contains(scene)) throw DeliveryDocument.Invalid("scene");
        if (id.HasValue)
        {
            var t = doc.Templates.Find(x => x.Id == id);
            if (t is null || !scene.StartsWith(t.Channel + "-", StringComparison.Ordinal)) throw DeliveryDocument.Invalid("template");
            DeliveryDocument.Check(t, Connections(doc).FirstOrDefault(x => x.Id == t.ConnectionId));
        }
        doc.Routes[scene] = id;
    }

    internal static void Remove(DeliveryDocument doc, string kind, Guid id)
    {
        if (kind == "connections")
        {
            if (DeliveryDocument.FromDeployment(id) || doc.Templates.Any(t => t.ConnectionId == id)) throw DeliveryDocument.Conflict("connectionInUse");
            if (doc.Connections.RemoveAll(x => x.Id == id) == 0) throw DeliveryDocument.Invalid("connection");
            doc.Credentials.Remove(id);
        }
        else if (kind == "templates")
        {
            if (doc.Routes.ContainsValue(id)) throw DeliveryDocument.Conflict("templateInUse");
            if (doc.Templates.RemoveAll(x => x.Id == id) == 0) throw DeliveryDocument.Invalid("template");
        }
        else throw DeliveryDocument.Invalid("resource");
    }

    internal (DeliveryConnection Connection, DeliveryTemplate Template)? Resolve(DeliveryDocument doc, string channel, string purpose)
    {
        if (!doc.Routes.TryGetValue(channel + "-" + purpose, out var id) || !id.HasValue) return null;
        var t = doc.Templates.Find(x => x.Id == id && x.Channel == channel);
        var c = t is null ? null : Connections(doc).FirstOrDefault(x => x.Id == t.ConnectionId && x.Usage == channel);
        return c is null ? null : (c, t!);
    }

    internal DeliveryCredentials Credentials(DeliveryDocument doc, Guid id) => DeliveryDocument.FromDeployment(id) ? deployment.Secrets(id) :
        JsonSerializer.Deserialize<DeliveryCredentials>(Protector(id).Unprotect(doc.Credentials[id]))!;

    private IDataProtector Protector(Guid id) => protection.CreateProtector("Kun.Identity.Delivery.Credentials.v1", id.ToString("D"));
}
