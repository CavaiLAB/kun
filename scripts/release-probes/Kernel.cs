using System.Net;
using System.Text.Json;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Errors.AspNetCore;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddKunErrors();
await using var app = builder.Build();
app.MapGet("/health", (HttpContext context) =>
    context.Response.WriteAsync(NullTenantContext.Instance.IsMultiTenant ? "tenant" : "ready"));
app.MapGet("/missing", (HttpContext context) =>
    KunResults.Error(new Error(PlatformErrors.NotFound)).ExecuteAsync(context));
await app.StartAsync();
using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
var actual = await client.GetStringAsync("/health");
using var response = await client.GetAsync("/missing");
using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
await app.StopAsync();
if (actual != "ready") return 1;
if (response.StatusCode != HttpStatusCode.NotFound
    || response.Content.Headers.ContentType?.MediaType != "application/problem+json"
    || error.RootElement.GetProperty("type").GetString() != "https://kun.zcclaw.cn/problems/protocol/NOT_FOUND")
{
    Console.Error.WriteLine("Kun.Errors.AspNetCore returned an unexpected problem response.");
    return 1;
}
Console.WriteLine("Kun kernel consumer ready");
return 0;
