using FibonacciSample;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Primitives;
using Prometheus;

WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
// The Kubernetes demo reserves one internal port for HTTP/2 and keeps HTTP/1.1 probes.
if (builder.Configuration.GetValue<int?>("Fibonacci:H2cPort") is int h2cPort)
{
    builder.WebHost.ConfigureKestrel(options => options.ConfigureEndpointDefaults(endpoint =>
        endpoint.Protocols = endpoint.IPEndPoint?.Port == h2cPort ? HttpProtocols.Http2 : HttpProtocols.Http1));
}

IServiceCollection serviceCollection = builder.Services;
string functionName = builder.Configuration["SlimFaas:FunctionName"] ?? "fibonacci1";
string slimFaasBaseUrl = (
    builder.Configuration["SlimFaas:BaseUrl"] ??
    "http://slimfaas.slimfaas-demo.svc.cluster.local:5000").TrimEnd('/');

var openTelemetryConfig = builder.Configuration
    .GetSection("OpenTelemetry")
    .Get<OpenTelemetryConfig>() ?? new OpenTelemetryConfig();

builder.Services.AddOpenTelemetry(openTelemetryConfig);

serviceCollection.AddSingleton<Fibonacci, Fibonacci>();
serviceCollection.AddCors();
builder.Services.AddHttpClient("internal", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(60);
        c.DefaultRequestVersion = HttpVersion.Version11;
        c.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
        EnableMultipleHttp2Connections = true
    });
serviceCollection.AddSingleton<RequestCounter>();

serviceCollection.Configure<JsonOptions>(options =>
{
    options.JsonSerializerOptions.PropertyNamingPolicy = null;
    options.JsonSerializerOptions.TypeInfoResolver = JsonTypeInfoResolver.Combine(
        options.JsonSerializerOptions.TypeInfoResolver,
        FibonacciInputSerializerContext.Default,
        FibonacciOutputSerializerContext.Default,
        FibonacciRecursiveOutputSerializerContext.Default);
});

WebApplication app = builder.Build();
app.MapTourEndpoints(slimFaasBaseUrl);
app.MapAdmissionTour();
app.MapAgentTour(builder.Configuration["AgentTourRole"]);
app.UseCors(builder => builder
    .AllowAnyOrigin()
    .AllowAnyMethod()
    .AllowAnyHeader()
);

// Collecte des métriques HTTP (latence, codes, etc.)
app.UseHttpMetrics();

// Expose le endpoint Prometheus
app.MapMetrics("/metrics");

app.MapGet("/health", () => "OK");


app.MapGet("/hello/{name}", ([FromServices] ILogger<Fibonacci> logger, string name) =>
{
    logger.LogHelloCalledWithName(name);
    return $"Hello {name}!";
});

app.MapGet("/download", ([FromServices] ILogger<Fibonacci> logger) =>
{
    logger.LogDownloadCalled();
    string path = Path.Combine(Directory.GetCurrentDirectory(), "dog.png");
    return Results.File(path, "image/png");
});


app.MapPost("/fibonacci", (
    HttpContext httpContext,
    [FromServices] ILogger<Fibonacci> logger,
    [FromServices] Fibonacci fibonacci,
    FibonacciInput input) =>
{
    logger.LogFibonacciCalledWithInput(input.Input);
    // Log Authorization header if present
    if (httpContext.Request.Headers.TryGetValue("Authorization", out var authHeader))
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogAuthorizationHeader(authHeader.ToString());
        }
    }
    var output = new FibonacciOutput();
    output.Result = fibonacci.Run(input.Input);
    logger.LogFibonacciOutput(output.Result);
    return Results.Ok(output);
});

app.MapPost("/fibonacci4", async (
    [FromServices] ILogger<Fibonacci> logger,
    [FromServices] Fibonacci fibonacci,
    [FromServices] HttpClient client,
    FibonacciInput input) =>
{
    try
    {
        logger.LogFibonacci4InternalCalled(input.Input);

        using var resp = await client.PostAsJsonAsync(
            $"{slimFaasBaseUrl}/function/fibonacci4/fibonacci",
            new FibonacciInput { Input = input.Input - 1 },
            FibonacciInputSerializerContext.Default.FibonacciInput);

        resp.EnsureSuccessStatusCode(); // lève si 4xx/5xx

        var result1 = await resp.Content.ReadFromJsonAsync(
            FibonacciOutputSerializerContext.Default.FibonacciOutput);

        return Results.Ok(new FibonacciOutput { Result = result1!.Result });
    }
    catch (Exception ex)
    {
        logger.LogErrorInFibonacciRecursiveInternal(ex);
        return Results.BadRequest(new FibonacciRecursiveOutput());
    }
});

app.MapPost("/send-private-fibonacci-event", async (
    [FromServices] ILogger<Fibonacci> logger,
    [FromServices] Fibonacci fibonacci,
    [FromServices] HttpClient client,
    FibonacciInput input) =>
{
    logger.LogFibonacciPrivateEventCalled();

    using var response = await client.PostAsJsonAsync(
        $"{slimFaasBaseUrl}/publish-event/fibo-private/fibonacci",
        input, FibonacciInputSerializerContext.Default.FibonacciInput);

    logger.LogResponseStatusCode(response.StatusCode);
    logger.LogFibonacciInternalEventEnd();
    return Results.StatusCode((int)response.StatusCode);
});

app.MapPost("/fibonacci-recursive", async (
    [FromServices] IHttpClientFactory factory,
    [FromServices] ILogger<Fibonacci> logger,
    [FromServices] Fibonacci fibonacci,
    FibonacciInput input) =>
{
    try
    {
        var client = factory.CreateClient("internal");
        logger.LogFibonacciRecursiveInternalCalled(input.Input);

        if (input.Input <= 2)
            return Results.Ok(new FibonacciRecursiveOutput { Result = 1, NumberCall = 1 });

        var t1 = client.PostAsJsonAsync(
            $"{slimFaasBaseUrl}/function/fibonacci3/fibonacci-recursive",
            new FibonacciInput { Input = input.Input - 1 },
            FibonacciInputSerializerContext.Default.FibonacciInput);

        var t2 = client.PostAsJsonAsync(
            $"{slimFaasBaseUrl}/function/fibonacci3/fibonacci-recursive",
            new FibonacciInput { Input = input.Input - 2 },
            FibonacciInputSerializerContext.Default.FibonacciInput);

        using var r1 = await t1;
        using var r2 = await t2;

        r1.EnsureSuccessStatusCode();
        r2.EnsureSuccessStatusCode();

        var res1 = await r1.Content.ReadFromJsonAsync(
            FibonacciRecursiveOutputSerializerContext.Default.FibonacciRecursiveOutput);
        var res2 = await r2.Content.ReadFromJsonAsync(
            FibonacciRecursiveOutputSerializerContext.Default.FibonacciRecursiveOutput);

        var output = new FibonacciRecursiveOutput
        {
            Result = res1!.Result + res2!.Result,
            NumberCall = res1.NumberCall + res2.NumberCall + 1
        };
        logger.LogCurrentOutput(output.Result);
        return Results.Ok(output);
    }
    catch (Exception ex)
    {
        logger.LogErrorInFibonacciRecursiveInternal2(ex);
        return Results.BadRequest(new FibonacciRecursiveOutput());
    }
});

app.MapGet("/error", async () =>
{
    await Task.Delay(100);
    throw new InvalidOperationException("Error");
});


var receipts = ComputeJournal.Open(builder.Configuration["Fibonacci:ReceiptDirectory"], functionName);
app.MapPost("/compute", async (HttpContext context, [FromServices] RequestCounter counter, [FromBody] JsonElement body) =>
{
    counter.Begin();
    try
    {
        receipts?.Record(context, body, "started");
        Console.WriteLine("[fib] body: " + body.GetRawText());
        Console.WriteLine($"InProgress: {counter.InProgress}");
        Console.WriteLine($"State: {counter.State}");
        Console.WriteLine($"Completed: {counter.Completed}");
        Console.WriteLine($"Total: {counter.Completed+counter.InProgress}");
        await Task.Delay(100);
        receipts?.Record(context, body, "completed");

        return Results.Ok(new
        {
            state            = counter.State,
            runningRequests  = counter.InProgress,
            finishedRequests = counter.Completed
        });
    }
    finally
    {
        counter.End();
    }
});

app.MapPost("/computeVerySlow", async ([FromServices] RequestCounter counter, [FromBody] JsonElement body) =>
{
    counter.Begin();
    try
    {
        Console.WriteLine("[fib] body: " + body.GetRawText());
        Console.WriteLine($"InProgress: {counter.InProgress}");
        Console.WriteLine($"State: {counter.State}");
        Console.WriteLine($"Completed: {counter.Completed}");
        Console.WriteLine($"Total: {counter.Completed+counter.InProgress}");
        await Task.Delay(1000 * 60 * 10); // 10 Minutes

        return Results.Ok(new
        {
            state            = counter.State,
            runningRequests  = counter.InProgress,
            finishedRequests = counter.Completed
        });
    }
    finally
    {
        counter.End();
    }
});


app.MapPost("/computeWithCallback", async (
    HttpContext ctx,
    [FromServices] IHttpClientFactory factory,
    [FromServices] RequestCounter counter,
    [FromBody] JsonElement body) =>
{
    counter.Begin();
    try
    {
        var elementId = ctx.Request.Headers.TryGetValue("SlimFaas-Element-Id", out StringValues hdr)
            && !StringValues.IsNullOrEmpty(hdr)
                ? hdr.ToString()
                : "";

        Console.WriteLine("[fib] body: " + body.GetRawText());
        Console.WriteLine($"InProgress: {counter.InProgress}");
        Console.WriteLine($"State: {counter.State}");
        Console.WriteLine($"Completed: {counter.Completed}");
        Console.WriteLine($"Total: {counter.Completed + counter.InProgress}");

        string producerToken = ctx.Request.Headers["SlimFaas-Producer-Token"].ToString();
        // 2) Lancer ton travail asynchrone (ex: appel interne) en arrière-plan
        _ = Task.Run(async () =>
        {
            await Task.Delay(10000);
            var client = factory.CreateClient("internal");
            var status = "success";
            if (body.GetRawText() == "{}")
            {
                status = "error";
            }

            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                $"{slimFaasBaseUrl}/async-function-callback/{functionName}/{elementId}/{status}")
            {
                Content = JsonContent.Create(new { })
            };
            if (producerToken.Length > 0) req.Headers.Add("SlimFaas-Producer-Token", producerToken);
            using var response = await client.SendAsync(req);

        });
        var statusUrl = $"/operations/{elementId}/status";
        var payload = new
        {
            elementId,
            state            = counter.State,
            runningRequests  = counter.InProgress,
            finishedRequests = counter.Completed
        };

        ctx.Response.Headers.Append("slimfaas-element-id", elementId);
        return Results.Accepted(statusUrl, payload);
    }
    finally
    {
        counter.End();
    }
});



app.Run();

public record FibonacciInput {
    public int Input { get; set; }
}



[JsonSerializable(typeof(FibonacciInput))]
[JsonSourceGenerationOptions(WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial class FibonacciInputSerializerContext : JsonSerializerContext
{
}

public record FibonacciOutput {
    public long Result { get; set; }
}


[JsonSerializable(typeof(FibonacciOutput))]
[JsonSourceGenerationOptions(WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial class FibonacciOutputSerializerContext : JsonSerializerContext
{
}

public record FibonacciRecursiveOutput {
    public int Result { get; set; }
    public int NumberCall { get; set; }
}

[JsonSerializable(typeof(FibonacciRecursiveOutput))]
[JsonSourceGenerationOptions(WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial class FibonacciRecursiveOutputSerializerContext : JsonSerializerContext
{
}
