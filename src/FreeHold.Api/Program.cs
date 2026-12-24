using FreeHold.Api.Setup;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddFreeHold();

var app = builder.Build();

app.UseFreeHold();
app.MapDefaultEndpoints();

app.Run();
