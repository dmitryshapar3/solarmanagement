using DeyeSolar.Web.Api;
using DeyeSolar.Web.Auth;
using DeyeSolar.Web.Billing;
using DeyeSolar.Web.Integrations;
using DeyeSolar.Web.Localization;
using DeyeSolar.Web.Redesign;
using DeyeSolar.Web.Tenancy;

namespace DeyeSolar.Web.Operations;

public static class ApplicationPipeline
{
    public static void UseSolarApplication(this WebApplication app, DeploymentConfiguration deployment)
    {
        if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/Error");
        // Probes never resolve account, billing, language or installation state, including with stale cookies.
        app.UseApplicationHealth();
        if (!string.IsNullOrWhiteSpace(deployment.TrustedProxyAddresses)) app.UseForwardedHeaders();
        app.UseMiddleware<ResponseSecurityHeaders>();
        app.UseMiddleware<ApiExceptionMiddleware>();
        app.UseMiddleware<LegacyUiRedirects>();
        app.UseStaticFiles();
        app.UseRouting();
        // Unmapped API paths must never reach the page fallback or resolve account/tenant services.
        app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<UnknownApiEndpoint>() is not null)
            {
                await UnknownApiAsync(context);
                return;
            }
            await next(context);
        });
        app.UseRateLimiter();
        app.UseAccountIdentityOrigin();
        app.UseAuthentication();
        app.UseMiddleware<LanguageMiddleware>();
        app.UseAuthorization();
        app.UseMiddleware<BillingAccessMiddleware>();
        app.UseMiddleware<InstallationBindingMiddleware>();
        app.UseMiddleware<InstallationPermissionMiddleware>();
        app.MapAppleBilling();
        app.MapMobileApi();
        app.MapDynamicIntegrations();
        app.MapAccountIdentityApi();
        app.MapAccountSecurityApi();
        app.MapAccountManagementApi();
        app.MapAppleIdentity();
        app.MapUserLanguage();
        app.MapGoogleIdentity();
        app.MapExportSalesApi();
        app.MapIntegrationManagement();
        app.MapRedesignApi();
        app.MapBlazorHub();
        app.MapRazorPages();
        app.Map("/api/{**path}", UnknownApiAsync)
            .WithOrder(int.MaxValue - 1).WithMetadata(new UnknownApiEndpoint()).AllowAnonymous();
        app.MapFallbackToPage("/_Host").RequireAuthorization();
    }

    private static Task UnknownApiAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(new { code = "endpoint_not_found", message = "The requested endpoint does not exist." },
            cancellationToken: context.RequestAborted);
    }

    private sealed class UnknownApiEndpoint { }
}
