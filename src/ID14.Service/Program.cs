using ID14.Service;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "ID14OpenDriver");
builder.Services.AddSingleton<PnpWatchdog>();
builder.Services.AddSingleton<StateHub>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StateHub>());
builder.Services.AddHostedService<PipeServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PnpWatchdog>());
builder.Logging.AddEventLog(s => { s.SourceName = "ID14OpenDriver"; });
builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(StateHub.DataDir, "service.log")));
builder.Build().Run();
