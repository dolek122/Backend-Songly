using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Songly.Common.Modules;
using Songly.Common.Persistence;
using Songly.Identity.AccountDeletion;
using Songly.Identity.Administration;
using Songly.Identity.Contracts;
using Songly.Identity.Http;
using Songly.Identity.LocalDevelopment;
using Songly.Identity.PasswordReset;
using Songly.Identity.Persistence;
using Songly.Identity.Registration;
using Songly.Identity.Security;
using Songly.Identity.Sessions;

namespace Songly.Identity;

/// <summary>
/// Registration, login, sessions and tokens, password reset, account deletion (orchestrates
/// erasing data in every other module).
/// </summary>
public sealed class IdentityModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddModuleDbContext<IdentityDbContext>();
        services.AddSonglyAuthentication(configuration);
        services.AddSingleton<PasswordHasher>();
        services.AddSingleton<IdentityMetrics>();
        services.AddScoped<TokenIssuer>();
        services.AddScoped<AuthService>();
        services.AddScoped<ISuspendedAccounts, SuspendedAccounts>();
        services.AddScoped<UserDirectory>();
        services.AddScoped<IUserEmailDirectory>(provider => provider.GetRequiredService<UserDirectory>());
        services.AddScoped<IAdminDirectory>(provider => provider.GetRequiredService<UserDirectory>());

        services.AddOptions<SessionCleanupOptions>()
            .Bind(configuration.GetSection(SessionCleanupOptions.Section))
            // A negative retention would move the cutoff into the future and delete sessions
            // that are still valid, logging their owners out.
            .Validate(
                o => o.Interval > TimeSpan.Zero && o.Retention >= TimeSpan.Zero && o.BatchSize > 0 && o.MaxBatchesPerRun > 0,
                $"{SessionCleanupOptions.Section}: Interval, BatchSize and MaxBatchesPerRun must be positive, Retention must not be negative")
            .ValidateOnStart();
        services.AddHostedService<SessionCleanupJob>();

        services.AddOptions<LoginLimitOptions>().Bind(configuration.GetSection(LoginLimitOptions.Section));
        services.AddScoped<LoginAttemptLimiter>();
        services.AddOptions<RegistrationOptions>().Bind(configuration.GetSection(RegistrationOptions.Section));
        services.AddScoped<RegistrationMailer>();
        services.AddScoped<RegistrationService>();
        services.AddHostedService<PendingRegistrationCleanupJob>();

        services.AddOptions<PasswordResetOptions>().Bind(configuration.GetSection(PasswordResetOptions.Section));
        services.AddScoped<PasswordResetMailer>();
        services.AddScoped<PasswordResetService>();

        services.AddOptions<AccountDeletionOptions>().Bind(configuration.GetSection(AccountDeletionOptions.Section));
        services.AddScoped<AccountEraser>();
        services.AddScoped<AccountDeletionMailer>();
        services.AddScoped<AccountDeletionService>();

        services.AddSingleton<AdministrationMetrics>();
        services.AddScoped<AccountSuspensionService>();
        services.AddScoped<AdminRoleService>();

        services.AddOptions<LocalDevAccountsOptions>().Bind(configuration.GetSection(LocalDevAccountsOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<LocalDevAccountsOptions>, LocalDevAccountsOptionsValidator>();
        services.AddHostedService<LocalDevAccountsSeeder>();
    }

    public void UsePipeline(IApplicationBuilder app) => app.UseSonglyAuthentication();

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapAuthEndpoints();
        endpoints.MapAdminEndpoints();
        endpoints.MapAccountDeletionPages();
    }
}
