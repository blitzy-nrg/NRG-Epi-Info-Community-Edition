using EpiInfo.Api;
using EpiInfo.Api.Hosting;
using Microsoft.AspNetCore.Connections;

WebApplication app;
try
{
    app = ApiApplication.Build(args);
}
catch (InvalidOperationException exception) when (exception is LoopbackGuardException or ApiConfigurationException)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

await using var application = app;
await ApiApplication.WarmUpAsync(application.Services);
try
{
    await application.StartAsync();
}
catch (IOException exception) when (exception.InnerException is AddressInUseException)
{
    Console.Error.WriteLine("The listen port is already in use.");
    return 3;
}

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
