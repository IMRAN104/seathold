using System.Text.Json.Serialization;
using SeatHold.Api;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase)));
var settings = builder.Services.AddSeatStore(builder.Configuration);

var app = builder.Build();

await app.PrepareStoreAsync(settings);
app.MapGet("/", () => Results.Text("SeatHold is up. Try GET /events/{id}/seats\n"));
app.MapSeatHold();

app.Run();

// Lets WebApplicationFactory find the entry point in tests.
public partial class Program;
