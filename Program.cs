// using System.ServiceProcess;
// using LockScreenMuteService;
// using Microsoft.Extensions.Hosting.WindowsServices;
// using Microsoft.Extensions.Options;

// var builder = Host.CreateApplicationBuilder(args);
// builder.Services.AddWindowsService(options =>
// {
//    options.ServiceName = "LockScreenMuteService";
// });
// builder.Services.AddSingleton<SessionLockTracker>();
// if (WindowsServiceHelpers.IsWindowsService())
// {
//     builder.Services.AddSingleton<IHostLifetime, LockScreenServiceLifetime>();
// }
// builder.Services.AddHostedService<Worker>();

// var host = builder.Build();
// host.Run();

// internal sealed class LockScreenServiceLifetime : WindowsServiceLifetime
// {
//     private readonly SessionLockTracker _tracker;

//     public LockScreenServiceLifetime(
//         IHostEnvironment environment,
//         IHostApplicationLifetime applicationLifetime,
//         ILoggerFactory loggerFactory,
//         IOptions<HostOptions> optionsAccessor,
//         IOptions<WindowsServiceLifetimeOptions> windowsServiceOptionsAccessor,
//         SessionLockTracker tracker)
//         : base(environment, applicationLifetime, loggerFactory, optionsAccessor, windowsServiceOptionsAccessor)
//     {
//         _tracker = tracker;
//         CanHandleSessionChangeEvent = true;
//     }

//     protected override void OnSessionChange(SessionChangeDescription changeDescription)
//     {
//         _tracker.OnSessionChange(changeDescription);
//         base.OnSessionChange(changeDescription);
//     }
// }
