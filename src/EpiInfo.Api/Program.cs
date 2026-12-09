using EpiInfo.Api;
using EpiInfo.Api.Hosting;

WebApplication app;
try
{
    app = ApiApplication.Build(args);
}
catch (LoopbackGuardException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

await using var application = app;
await application.StartAsync();
try
{
    LoopbackGuard.VerifyListening(application);
}
catch (LoopbackGuardException)
{
    await application.StopAsync();
    return 1;
}

await application.WaitForShutdownAsync();
return 0;
