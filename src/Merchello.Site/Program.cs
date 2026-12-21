using Merchello;

var builder = WebApplication.CreateBuilder(args);

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello()
    .Build();

var app = builder.Build();

await app.BootUmbracoAsync();

// When deployed behind a reverse proxy (Nginx, Cloudflare, Azure Front Door, Docker ingress),
// enable Merchello:ReverseProxy (Enabled=true + explicit KnownProxies/KnownNetworks) in appsettings.json
// or set ASPNETCORE_FORWARDEDHEADERS_ENABLED=true so rate limiting observes real client IPs.
app.UseUmbraco()
    .WithMiddleware(u =>
    {
        u.UseBackOffice();
        u.UseWebsite();
    })
    .WithEndpoints(u =>
    {
        u.UseBackOfficeEndpoints();
        u.UseWebsiteEndpoints();
    });

await app.RunAsync();
