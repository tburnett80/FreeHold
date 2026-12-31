using FreeHold.Core.Accessors;
using FreeHold.Core.Telemetry;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace FreeHold.Api.Setup;

/// <summary>What is added to the server only while telemetry is on.</summary>
internal static class TelemetrySetup
{
    public static void AddFreeHoldTelemetry(this IServiceCollection services, DatabaseProvider provider)
    {
        var system = provider switch
        {
            DatabaseProvider.PostgreSql => "postgresql",
            DatabaseProvider.SqlServer => "microsoft.sql_server",
            _ => "sqlite",
        };
        services.Watch<IUserAccessor>(accessor => AccessorProxy.ForDatabase(accessor, system, "users"));
        services.Watch<IFileIndexAccessor>(accessor => AccessorProxy.ForDatabase(accessor, system, "files"));
        services.Watch<IRecordAccessor>(accessor => AccessorProxy.ForDatabase(accessor, system, "records"));
        services.Watch<IFileContentAccessor>(accessor => AccessorProxy.ForDisk(accessor, "content"));
        services.Watch<IThumbnailAccessor>(accessor => AccessorProxy.ForDisk(accessor, "thumbnails"));
        services.Watch<IRecordContentAccessor>(accessor => AccessorProxy.ForDisk(accessor, "record_content"));
        services.Watch<IPreviousCopyAccessor>(accessor => AccessorProxy.ForDisk(accessor, "previous_copies"));
        services.Watch<IFolderAccessor>(accessor => AccessorProxy.ForDisk(accessor, "folders"));
        services.AddHostedService<HealthSignals>();

        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, bearer =>
        {
            bearer.Events ??= new JwtBearerEvents();
            var next = bearer.Events.OnAuthenticationFailed;
            bearer.Events.OnAuthenticationFailed = async context =>
            {
                FreeHoldSignals.SignInFailed(
                    await IsUnreachableAsync(context.Options, context.HttpContext.RequestAborted)
                        ? "provider_unreachable"
                        : Reason(context.Exception));
                await next(context);
            };
        });
    }

    /// <summary>Why a token was not accepted, as one of a fixed set of words.</summary>
    private static string Reason(Exception exception) => exception switch
    {
        SecurityTokenExpiredException => "expired",
        SecurityTokenInvalidIssuerException => "wrong_issuer",
        SecurityTokenInvalidAudienceException => "wrong_audience",
        SecurityTokenSignatureKeyNotFoundException => "unknown_key",
        SecurityTokenInvalidSignatureException => "bad_signature",
        _ => "invalid",
    };

    // Without the provider's description no issuer or key is known, so the failure itself only says "wrong".
    private static async Task<bool> IsUnreachableAsync(JwtBearerOptions options, CancellationToken cancellationToken)
    {
        if (options.ConfigurationManager is not { } manager)
        {
            return false;
        }

        try
        {
            await manager.GetConfigurationAsync(cancellationToken);
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    // Puts a watcher in front of whatever is registered, which stays the concrete class the settings chose.
    private static void Watch<T>(this IServiceCollection services, Func<T, T> watch)
        where T : class
    {
        var registered = services.Last(service => service.ServiceType == typeof(T));
        services.Remove(registered);
        services.Add(ServiceDescriptor.Describe(
            typeof(T),
            provider => watch((T)(registered.ImplementationInstance
                ?? registered.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!))),
            registered.Lifetime));
    }
}
