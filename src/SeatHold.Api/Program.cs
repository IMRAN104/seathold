using System.Text.Json.Serialization;
using SeatHold.Api;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase)));
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
var settings = builder.Services.AddSeatStore(builder.Configuration);

var app = builder.Build();
app.Logger.LogInformation("Using the {Store} seat store, holds last {Seconds}s", settings.Store, settings.HoldSeconds);

app.UseApiErrorHandler();
// CSS, JS, fonts and the favicon from wwwroot; the HTML shells go through WebUi.
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = WebUi.SetCacheHeaders });
// Browsers get HTML at / and /events/{id}/seats; other clients keep text and JSON.
app.MapWebUi();
app.MapSeatHold();

app.Run();

// Lets WebApplicationFactory find the entry point in tests.
public partial class Program;
