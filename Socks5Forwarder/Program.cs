using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Socks5Forwarder.Core;
using Socks5Forwarder.Logging;
using Socks5Forwarder.Models;
using Socks5Forwarder.Routing;
using Socks5Forwarder.Rules;

// 1. Minimal logging configuration
var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.AddConsoleFormatter<CustomConsoleFormatter, ConsoleFormatterOptions>();
    builder.AddConsole(options => options.FormatterName = CustomConsoleFormatter.FormatterName);
    builder.SetMinimumLevel(LogLevel.Information);
});
var logger = loggerFactory.CreateLogger<Socks5Server>();

// 2. Load configuration
var config = new ConfigurationBuilder().AddJsonFile("appsettings.json").Build();
var appConfig = config.GetSection("ProxyConfig").Get<AppConfig>()!;

// 3. Initialize rules (without DI container)
var ruleEngine = new RuleEngine();
foreach (var file in appConfig.DomainRulesFiles)
    if (File.Exists(file))
        ruleEngine.LoadDomainRules(File.ReadAllLines(file));
foreach (var file in appConfig.CidrRulesFiles)
    if (File.Exists(file))
        ruleEngine.LoadCidrRules(File.ReadAllLines(file));

var router = new Router(ruleEngine, new DirectConnector(loggerFactory.CreateLogger<DirectConnector>()),
                       new UpstreamForwarder(appConfig.UpstreamSocks5, loggerFactory.CreateLogger<UpstreamForwarder>()),
                       loggerFactory.CreateLogger<Router>());

// 4. Start Socket listener directly
using var cts = new CancellationTokenSource();
var server = new Socks5Server(router, logger, appConfig);
Console.CancelKeyPress += (s, e) => { cts.Cancel(); e.Cancel = true; };
await server.StartAsync(cts.Token);
