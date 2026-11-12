using DocuMind.Api;
using DocuMind.Application;
using DocuMind.Infrastructure;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

// Do not advertise the server software.
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

// preserveStaticLogger: the host's logger is NOT also assigned to Serilog's process-wide static Log.Logger. Nothing here uses the
// static logger, and with several app instances in one process (the integration tests) each host would otherwise overwrite it,
// and disposing any host would replace it with a silent one: loggers the framework creates while the static one belongs to another
// host (JwtBearer's, per request) wrote to a logger without that host's sinks, and tests that assert "no Error was logged" could
// pass for the wrong reason. A real process has one host, so production behaves the same either way.
builder.Host.UseSerilog(
    (context, services, logger) => logger
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console(new RenderedCompactJsonFormatter()),
    preserveStaticLogger: true);

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddApi(builder.Configuration);

var app = builder.Build();

app.UseApi();

app.Run();

public partial class Program;
