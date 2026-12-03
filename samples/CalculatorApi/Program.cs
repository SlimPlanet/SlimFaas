using CalculatorApi;
using System.Net.Mime;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);

// Add OpenAPI/Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Calculator API",
        Version = "v1",
        Description = "A tiny, well-documented Minimal API for basic arithmetic operations (add, multiply, divide).",
        Contact = new OpenApiContact
        {
            Name = "API Support",
            Email = "support@example.com"
        },
        License = new OpenApiLicense
        {
            Name = "MIT License"
        }
    });

    // Include XML comments if produced (helpful for DTOs)
    var xmlPath = Path.Combine(AppContext.BaseDirectory, $"{typeof(Program).Assembly.GetName().Name}.xml");
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath, includeControllerXmlComments: true);
    }

    // Keep the published schema IDs for the calculator's request and response.
    options.CustomSchemaIds(type => type == typeof(CalculationRequest) || type == typeof(CalculationResult)
        ? type.Name
        : type.FullName!.Replace("+", ".", StringComparison.Ordinal));
});

var app = builder.Build();

// Enable Swagger by default (dev & prod)
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "Calculator API v1");
    c.DocumentTitle = "Calculator API";
});

// Basic health route
app.MapGet("/", () => Results.Redirect("/swagger"))
   .ExcludeFromDescription();

// Endpoint metadata (WithSummary / WithDescription) replaces the deprecated WithOpenApi callbacks;
// Swashbuckle reads it to fill the operation summary and description.
var group = app.MapGroup("/api/v1/calculator")
    .WithTags("Calculator");


// ADD
group.MapPost("/add",
    Results<Ok<CalculationResult>, BadRequest<ProblemDetails>> (CalculationRequest body) =>
    {
        var result = body.A + body.B;
        return TypedResults.Ok(new CalculationResult("add", body.A, body.B, result));
    })
.WithName("Add")
.Accepts<CalculationRequest>("application/json")
.Produces<CalculationResult>(StatusCodes.Status200OK, "application/json")
.Produces<ProblemDetails>(StatusCodes.Status400BadRequest, "application/json")
.WithSummary("Add two numbers")
.WithDescription("Returns the sum of operands `A` and `B`. Uses IEEE 754 double-precision.");

// MULTIPLY
group.MapPost("/multiply",
    Results<Ok<CalculationResult>, BadRequest<ProblemDetails>> (CalculationRequest body) =>
    {
        var result = body.A * body.B;
        return TypedResults.Ok(new CalculationResult("multiply", body.A, body.B, result));
    })
.WithName("Multiply")
.Accepts<CalculationRequest>("application/json")
.Produces<CalculationResult>(StatusCodes.Status200OK, "application/json")
.Produces<ProblemDetails>(StatusCodes.Status400BadRequest, "application/json")
.WithSummary("Multiply two numbers")
.WithDescription("Returns the product of operands `A` and `B`. Uses IEEE 754 double-precision.");

// DIVIDE
group.MapPost("/divide",
    Results<Ok<CalculationResult>, BadRequest<ProblemDetails>> (CalculationRequest body) =>
    {
        if (body.B == 0)
        {
            return TypedResults.BadRequest(CreateProblem(
                title: "Division by zero",
                detail: "The divisor 'B' must be non-zero.",
                instance: "/api/v1/calculator/divide"));
        }
        var result = body.A / body.B;
        return TypedResults.Ok(new CalculationResult("divide", body.A, body.B, result,
            double.IsFinite(result) ? null : "Result is non-finite (Infinity or NaN)."));
    })
.WithName("Divide")
.Accepts<CalculationRequest>("application/json")
.Produces<CalculationResult>(StatusCodes.Status200OK, "application/json")
.Produces<ProblemDetails>(StatusCodes.Status400BadRequest, "application/json")
.WithSummary("Divide two numbers")
.WithDescription("Returns `A / B`. `B` must be non-zero. Uses IEEE 754 double-precision.");

app.Run();

static ProblemDetails CreateProblem(string title, string detail, string instance, int status = StatusCodes.Status400BadRequest)
    => new()
    {
        Title = title,
        Detail = detail,
        Instance = instance,
        Status = status,
        Type = "about:blank"
    };
