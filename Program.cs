using LockScreenMuteService;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
   options.ServiceName = "LockScreenMuteService";
});
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
