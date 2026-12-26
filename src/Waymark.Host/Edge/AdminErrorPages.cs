using Microsoft.AspNetCore.Diagnostics;

namespace Waymark.Host.Edge;

/// <summary>
/// The admin UI's own pages for an address that leads nowhere and for a request that failed. Both run a request again on another path, which needs the
/// app's routing: a branch made with UseWhen has none of it, and the answer stays empty there. So they are set up on the app itself, and say per
/// request whether they apply.
/// </summary>
public static class AdminErrorPages
{
    public const string NotFoundPath = "/not-found";
    public const string ErrorPath = "/Error";

    /// <summary>Shows the not-found page for a page of the admin UI that does not exist. OAuth and MCP clients keep the plain status codes.</summary>
    public static IApplicationBuilder UseAdminNotFoundPage(this IApplicationBuilder app, Func<HttpContext, bool> isAdmin)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(isAdmin);
        app.UseStatusCodePagesWithReExecute(NotFoundPath, createScopeForStatusCodePages: true);
        return app.Use(async (context, next) =>
        {
            await next(context);
            var isMissingPage = context.Response.StatusCode == StatusCodes.Status404NotFound
                && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                && isAdmin(context);
            if (!isMissingPage && context.Features.Get<IStatusCodePagesFeature>() is { } pages)
            {
                pages.Enabled = false;
            }
        });
    }

    /// <summary>Shows the error page when a request to the admin UI fails; every other client gets a short JSON answer.</summary>
    public static IApplicationBuilder UseAdminErrorPage(this IApplicationBuilder app, Func<HttpContext, bool> isAdmin)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(isAdmin);
        app.UseExceptionHandler(ErrorPath, createScopeForErrors: true);
        // Inside the one above, so it answers first and the admin page never reaches the tunnel.
        return app.UseWhen(context => !isAdmin(context), tunnel => tunnel.UseExceptionHandler(errors => errors.Run(async context =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new { error = "server_error" });
        })));
    }
}
