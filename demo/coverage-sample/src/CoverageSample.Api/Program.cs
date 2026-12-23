using CoverageSample.Api;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<GreetingService>();

var app = builder.Build();

app.MapGet("/health", (GreetingService greetingService) =>
    Results.Ok(new HealthResponse(greetingService.GetHealthStatus(0))));

app.MapGet("/greet/{name}", (string name, GreetingService greetingService) =>
    Results.Ok(new GreetingResponse(greetingService.Greet(name))));

app.Run();
