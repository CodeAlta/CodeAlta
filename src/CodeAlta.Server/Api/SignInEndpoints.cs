using System.Text.Json.Serialization.Metadata;
using CodeAlta.Fleet.Protocol.Api;
using CodeAlta.Server.Identity;
using CodeAlta.Server.Services;
using CodeAlta.Server.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace CodeAlta.Server.Api;

/// <summary>
/// Sign-in (<c>doc/fleet/identity.md</c>): the methods a person may use, the start and the completion of a sign-in
/// through the system browser of a device (or the polls of a device code), the server's own passkey page, and the
/// settings an owner changes.
/// </summary>
internal static class SignInEndpoints
{
    public static void Map(RouteGroupBuilder api, WebApplication app)
    {
        var signIn = api.MapGroup("/sign-in");
        signIn.MapGet("/methods", async (SignInService service, CancellationToken token)
                => Results.Json(await service.GetMethodsAsync(token).ConfigureAwait(false), FleetSignInJsonContext.Default.SignInMethodsResponse))
            .WithMetadata(new AllowUnknownDeviceAttribute(), new RateLimitedAttribute(RateLimitedActions.SignInMethods))
            .Produces<SignInMethodsResponse>()
            .WithSummary("The ways a person may sign in to this server now; needs no device.");

        signIn.MapPost("/start", async (StartSignInRequest? request, HttpContext context, SignInService service) =>
                Results.Json(await service.StartAsync(request, DeviceAuthenticationMiddleware.GetSigned(context), ApiEndpoints.Origin(context), context, context.RequestAborted)
                    .ConfigureAwait(false), FleetSignInJsonContext.Default.StartSignInResponse))
            .WithMetadata(new AllowUnknownDeviceAttribute(), new RateLimitedAttribute(RateLimitedActions.SignInStart))
            .Produces<StartSignInResponse>()
            .WithSummary("Starts a sign-in through the system browser of a device, signed by its key: the address to open, which comes back to its loopback address.");

        signIn.MapPost("/complete", async (CompleteSignInRequest? request, HttpContext context, SignInService service) =>
                Results.Json(await service.CompleteAsync(request, DeviceAuthenticationMiddleware.GetSigned(context), ApiEndpoints.Origin(context), context.RequestAborted)
                    .ConfigureAwait(false), FleetSignInJsonContext.Default.CompleteSignInResponse))
            .WithMetadata(new AllowUnknownDeviceAttribute(), new RateLimitedAttribute(RateLimitedActions.SignInComplete))
            .Produces<CompleteSignInResponse>()
            .WithSummary("Completes a sign-in with the code the browser brought back, signed by the key that started it, once: a grant to enroll that device, or a link.");

        signIn.MapPost("/poll", async (PollSignInRequest? request, HttpContext context, SignInService service) =>
                Results.Json(await service.PollAsync(request, DeviceAuthenticationMiddleware.GetSigned(context), ApiEndpoints.Origin(context), context.RequestAborted)
                    .ConfigureAwait(false), FleetSignInJsonContext.Default.PollSignInResponse))
            .WithMetadata(new AllowUnknownDeviceAttribute(), new RateLimitedAttribute(RateLimitedActions.SignInPoll))
            .Produces<PollSignInResponse>()
            .WithSummary("Asks whether the person entered the code of a sign-in that uses one (GitHub), signed by the key that started it: pending, or what the sign-in gave, once.");

        signIn.MapPost("/passkey/options", async (PasskeyOptionsRequest? request, HttpContext context, SignInService service) =>
                Results.Json(await service.PasskeyOptionsAsync(request, context).ConfigureAwait(false), FleetSignInJsonContext.Default.PasskeyOptionsResponse))
            .WithMetadata(new AllowUnknownDeviceAttribute(), new RateLimitedAttribute(RateLimitedActions.Passkey))
            .Produces<PasskeyOptionsResponse>()
            .WithSummary("The options of the passkey ceremony of the server's sign-in page.");

        signIn.MapPost("/passkey/finish", async (PasskeyFinishRequest? request, HttpContext context, SignInService service) =>
                Results.Json(await service.PasskeyFinishAsync(request, ApiEndpoints.Origin(context), context).ConfigureAwait(false),
                    FleetSignInJsonContext.Default.PasskeyFinishResponse))
            .WithMetadata(new AllowUnknownDeviceAttribute(), new RateLimitedAttribute(RateLimitedActions.Passkey))
            .Produces<PasskeyFinishResponse>()
            .WithSummary("Ends the passkey ceremony of the server's sign-in page: where the browser goes back to the device.");

        signIn.MapGet("/settings", async (HttpContext context, SignInService service)
                => Results.Json(await service.GetSettingsAsync(DeviceAuthenticationMiddleware.GetDevice(context), context.RequestAborted).ConfigureAwait(false),
                    FleetSignInJsonContext.Default.SignInSettingsDto))
            .Produces<SignInSettingsDto>()
            .WithSummary("The sign-in settings of the organization, never the client secret; for an owner's controller device.");

        signIn.MapPut("/settings", (SetSignInSettingsRequest? request, HttpContext context, SignInService service) =>
                AuditedAsync(context, "sign_in.settings.set", actor => service.SetSettingsAsync(actor, request, ApiEndpoints.Origin(context), context.RequestAborted),
                    FleetSignInJsonContext.Default.SignInSettingsDto))
            .Produces<SignInSettingsDto>()
            .WithSummary("Changes the sign-in methods, the company's OpenID Connect provider and whether people must use it; for an owner's controller device.");

        signIn.MapPost("/settings/probe", async (ProbeSignInProviderRequest? request, HttpContext context, SignInService service)
                => Results.Json(await service.ProbeProviderAsync(DeviceAuthenticationMiddleware.GetDevice(context), request, context.RequestAborted).ConfigureAwait(false),
                    FleetSignInJsonContext.Default.ProbeSignInProviderResponse))
            .WithMetadata(new RateLimitedAttribute(RateLimitedActions.SignInProbe))
            .Produces<ProbeSignInProviderResponse>()
            .WithSummary("Reads the address of a company provider without saving it: the issuer the server would keep, its kind and its tenant; for an owner's controller device.");

        signIn.MapPost("/settings/approvals", (SetSignInSettingsRequest? request, HttpContext context, SignInService service) =>
                AuditedAsync(context, "sign_in.approval.request", actor => service.RequestApprovalAsync(actor, request, ApiEndpoints.Origin(context), context.RequestAborted),
                    FleetSignInJsonContext.Default.SignInApprovalDto))
            .Produces<SignInApprovalDto>()
            .WithSummary("Asks another controller device of the caller's owner to approve a change of the company sign-in; for an owner's controller device.");

        signIn.MapGet("/settings/approvals", async (HttpContext context, SignInService service)
                => Results.Json(await service.ListApprovalsAsync(DeviceAuthenticationMiddleware.GetDevice(context), context.RequestAborted).ConfigureAwait(false),
                    FleetSignInJsonContext.Default.ListResponseSignInApprovalDto))
            .Produces<ListResponse<SignInApprovalDto>>()
            .WithSummary("The changes of the company sign-in that wait for an approval of the caller's person.");

        signIn.MapGet("/settings/approvals/{id}", async (string id, HttpContext context, SignInService service)
                => Results.Json(await service.GetApprovalAsync(DeviceAuthenticationMiddleware.GetDevice(context), id, context.RequestAborted).ConfigureAwait(false),
                    FleetSignInJsonContext.Default.SignInApprovalDto))
            .Produces<SignInApprovalDto>()
            .WithSummary("A change that waits for an approval, or was approved.");

        signIn.MapPost("/link-approvals", (RequestLinkApprovalRequest? request, HttpContext context, SignInService service) =>
                AuditedAsync(context, "sign_in.link_approval.request", actor => service.RequestLinkApprovalAsync(actor, request, ApiEndpoints.Origin(context), context.RequestAborted),
                    FleetSignInJsonContext.Default.SignInLinkApprovalDto))
            .Produces<SignInLinkApprovalDto>()
            .WithSummary("Asks another approved controller device of the caller's person to approve a link of a way to sign in from the calling device.");

        signIn.MapGet("/link-approvals", async (HttpContext context, SignInService service)
                => Results.Json(await service.ListLinkApprovalsAsync(DeviceAuthenticationMiddleware.GetDevice(context), context.RequestAborted).ConfigureAwait(false),
                    FleetSignInJsonContext.Default.ListResponseSignInLinkApprovalDto))
            .Produces<ListResponse<SignInLinkApprovalDto>>()
            .WithSummary("The links of ways to sign in that wait for an approval of the caller's person.");

        signIn.MapGet("/link-approvals/{id}", async (string id, HttpContext context, SignInService service)
                => Results.Json(await service.GetLinkApprovalAsync(DeviceAuthenticationMiddleware.GetDevice(context), id, context.RequestAborted).ConfigureAwait(false),
                    FleetSignInJsonContext.Default.SignInLinkApprovalDto))
            .Produces<SignInLinkApprovalDto>()
            .WithSummary("A link that waits for an approval, or was approved.");

        signIn.MapPost("/link-approvals/{id}/approve", (string id, FleetSignedSignInApproval? request, HttpContext context, SignInService service) =>
                AuditedAsync(context, "sign_in.link_approval.approve", actor => service.ApproveLinkAsync(actor, id, request, ApiEndpoints.Origin(context), context.RequestAborted),
                    FleetSignInJsonContext.Default.SignInLinkApprovalDto))
            .Produces<SignInLinkApprovalDto>()
            .WithSummary("Approves a link of a way to sign in that another device of the caller's person asks for, with the approval the caller signed.");

        signIn.MapPost("/link-approvals/{id}/recovery-key", async (string id, FleetSignedSignInApproval? request, HttpContext context, SignInService service) =>
                Results.Json(await service.ApproveLinkWithRecoveryKeyAsync(id, request, ApiEndpoints.Origin(context), context.RequestAborted).ConfigureAwait(false),
                    FleetSignInJsonContext.Default.SignInLinkApprovalDto))
            .WithMetadata(new AllowUnknownDeviceAttribute(), new RateLimitedAttribute(RateLimitedActions.Recover))
            .Produces<SignInLinkApprovalDto>()
            .WithSummary("Approves a link of a way to sign in with the recovery key of the person who links, which signed the approval; the request names no device.");

        signIn.MapPost("/settings/approvals/{id}/approve", (string id, FleetSignedSignInApproval? request, HttpContext context, SignInService service) =>
                AuditedAsync(context, "sign_in.approval.approve", actor => service.ApproveAsync(actor, id, request, ApiEndpoints.Origin(context), context.RequestAborted),
                    FleetSignInJsonContext.Default.SignInApprovalDto))
            .Produces<SignInApprovalDto>()
            .WithSummary("Approves a change of the company sign-in that another device of the caller's person asks for, with the approval the caller signed.");

        signIn.MapGet("/logins", async (string? person, HttpContext context, SignInService service)
                => Results.Json(await service.ListLoginsAsync(DeviceAuthenticationMiddleware.GetDevice(context), person, context.RequestAborted).ConfigureAwait(false),
                    FleetSignInJsonContext.Default.ListResponseSignInLoginDto))
            .Produces<ListResponse<SignInLoginDto>>()
            .WithSummary("The sign-in methods and passkeys linked to the calling device's person, or to another person (?person=) for an owner or an admin.");

        signIn.MapDelete("/logins/{id}", (string id, string? person, HttpContext context, SignInService service) =>
                AuditedAsync(context, "sign_in.login.remove", actor => service.RemoveLoginAsync(actor, id, person, ApiEndpoints.Origin(context), context.RequestAborted),
                    FleetSignInJsonContext.Default.ListResponseSignInLoginDto))
            .Produces<ListResponse<SignInLoginDto>>()
            .WithSummary("Removes a linked account or a passkey: it signs nobody in afterwards. Not a company account, nor the last way in of an owner without a recovery key.");

        // The server's own sign-in page, for passkeys: WebAuthn runs in a browser, at the origin of the server.
        app.MapGet("/sign-in/passkey", (HttpContext context) => Page(context, PasskeyPage.Html, "text/html; charset=utf-8")).ExcludeFromDescription();
        app.MapGet("/sign-in/passkey.js", (HttpContext context) => Page(context, PasskeyPage.Script, "text/javascript; charset=utf-8")).ExcludeFromDescription();
    }

    private static IResult Page(HttpContext context, string content, string type)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Content-Type-Options"] = "nosniff";
        headers.CacheControl = "no-store";
        return Results.Text(content, type);
    }

    private static async Task<IResult> AuditedAsync<T>(HttpContext context, string action, Func<DeviceRecord, Task<T>> mutate, JsonTypeInfo<T> type)
    {
        var actor = DeviceAuthenticationMiddleware.GetDevice(context);
        try
        {
            return Results.Json(await mutate(actor).ConfigureAwait(false), type);
        }
        catch (CoordinatorException exception)
        {
            var store = context.RequestServices.GetRequiredService<ICoordinatorStore>();
            await store.AppendAuditAsync(ApiEndpoints.Origin(context).Audit(action, actor, actor.OrganizationId, exception.Code), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>The passkey page of the server: one button, the ceremony, and the way back to CodeAlta.</summary>
internal static class PasskeyPage
{
    public const string Html = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Sign in with a passkey - CodeAlta Server</title>
        <style>
        body { font-family: system-ui, sans-serif; margin: 0; min-height: 100vh; display: grid; place-items: center; background: #f4f5f7; color: #1c2127; }
        main { max-width: 26rem; padding: 2rem; background: #fff; border-radius: 8px; box-shadow: 0 1px 3px rgba(0,0,0,.12); }
        h1 { font-size: 1.25rem; margin: 0 0 .75rem; }
        p { line-height: 1.45; }
        button { font: inherit; padding: .55rem 1.1rem; border: 0; border-radius: 4px; background: #2d72d2; color: #fff; cursor: pointer; }
        button:disabled { opacity: .6; cursor: default; }
        @media (prefers-color-scheme: dark) { body { background: #1c2127; color: #f6f7f9; } main { background: #252a31; } }
        </style>
        </head>
        <body>
        <main>
        <h1>CodeAlta Server</h1>
        <p id="status">Use a passkey of this server to sign in on your computer.</p>
        <button id="go" type="button">Continue with a passkey</button>
        </main>
        <script src="passkey.js"></script>
        </body>
        </html>
        """;

    public const string Script = """
        "use strict";
        (() => {
          const status = document.getElementById("status");
          const button = document.getElementById("go");
          const query = new URLSearchParams(location.search);
          const attempt = query.get("attempt") || decodeURIComponent(location.hash.slice(1));
          if (query.has("attempt")) history.replaceState(null, "", location.pathname + location.hash);
          const show = text => { status.textContent = text; };
          if (!attempt) { show("Start the sign-in from CodeAlta."); button.hidden = true; return; }
          if (!window.PublicKeyCredential || !PublicKeyCredential.parseRequestOptionsFromJSON) {
            show("This browser does not support passkeys: open the address in a recent browser."); button.hidden = true; return;
          }
          const post = async (path, body) => {
            const response = await fetch(path, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(body) });
            const json = await response.json().catch(() => ({}));
            if (!response.ok) throw new Error(json.detail || json.title || String(response.status));
            return json;
          };
          button.addEventListener("click", async () => {
            button.disabled = true;
            try {
              const options = await post("../api/v1/sign-in/passkey/options", { attemptId: attempt });
              const json = JSON.parse(options.optionsJson);
              const credential = options.ceremony === "create"
                ? await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(json) })
                : await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(json) });
              const finish = await post("../api/v1/sign-in/passkey/finish", { attemptId: attempt, credentialJson: JSON.stringify(credential) });
              show("Done. You can close this window and go back to CodeAlta.");
              button.hidden = true;
              location.replace(finish.redirectUrl);
            } catch (error) {
              show("The passkey sign-in did not complete: " + error.message);
              button.disabled = false;
            }
          });
        })();
        """;
}
