namespace Microsoft.Extensions.DependencyInjection
{
    using System;
    using Microsoft.Extensions.Configuration;
    using Microsoft.Extensions.DependencyInjection.Extensions;
    using Microsoft.Extensions.Logging;
    using Microsoft.Extensions.Options;
    using OpenAuditLog;
    using OpenAuditLog.Storage;

    /// <summary>
    /// Registers OpenAuditLog with Microsoft.Extensions.DependencyInjection.
    /// </summary>
    public static class OpenAuditLogServiceCollectionExtensions
    {
        /// <summary>
        /// Register a singleton <see cref="AuditLog"/> (also resolvable as <see cref="IAuditLog"/>).  The container disposes it on shutdown.
        /// An <see cref="IAuditLogStore"/> registered in the container is used instead of the default SQLite store, and an
        /// <see cref="ILoggerFactory"/>, if registered, receives log output.
        /// </summary>
        /// <param name="services">Services.</param>
        /// <param name="configure">Optional options callback.</param>
        /// <returns>Builder for adding targets.</returns>
        public static IOpenAuditLogBuilder AddOpenAuditLog(this IServiceCollection services, Action<AuditLogOptions> configure = null)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));

            OptionsBuilder<AuditLogOptions> options = services.AddOptions<AuditLogOptions>();
            if (configure != null) options.Configure(configure);

            services.TryAddSingleton<AuditLog>(sp =>
            {
                AuditLogOptions resolved = sp.GetRequiredService<IOptions<AuditLogOptions>>().Value;
                AuditLog log = new AuditLog(resolved, sp.GetService<IAuditLogStore>(), sp.GetService<ILoggerFactory>());

                try
                {
                    foreach (AuditLogTargetRegistration registration in sp.GetServices<AuditLogTargetRegistration>())
                    {
                        log.AddTarget(registration.Factory(sp));
                    }
                }
                catch
                {
                    log.Dispose();
                    throw;
                }

                return log;
            });

            services.TryAddSingleton<IAuditLog>(sp => sp.GetRequiredService<AuditLog>());
            return new OpenAuditLogBuilder(services);
        }

        /// <summary>
        /// Register OpenAuditLog with options bound from configuration, for example <c>configuration.GetSection("OpenAuditLog")</c>.
        /// </summary>
        /// <param name="services">Services.</param>
        /// <param name="configuration">Configuration section.</param>
        /// <param name="configure">Optional callback applied after binding, for delegate-typed options such as Redactor.</param>
        /// <returns>Builder for adding targets.</returns>
        public static IOpenAuditLogBuilder AddOpenAuditLog(this IServiceCollection services, IConfiguration configuration, Action<AuditLogOptions> configure = null)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));

            services.Configure<AuditLogOptions>(configuration);
            return services.AddOpenAuditLog(configure);
        }

        /// <summary>
        /// Add a target created from the container.
        /// </summary>
        /// <param name="builder">Builder.</param>
        /// <param name="factory">Target factory.</param>
        /// <returns>Builder.</returns>
        public static IOpenAuditLogBuilder AddTarget(this IOpenAuditLogBuilder builder, Func<IServiceProvider, AuditLogTarget> factory)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            builder.Services.AddSingleton(new AuditLogTargetRegistration(factory));
            return builder;
        }

        /// <summary>
        /// Add a target instance.
        /// </summary>
        /// <param name="builder">Builder.</param>
        /// <param name="target">Target.</param>
        /// <returns>Builder.</returns>
        public static IOpenAuditLogBuilder AddTarget(this IOpenAuditLogBuilder builder, AuditLogTarget target)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            return builder.AddTarget(_ => target);
        }

        /// <summary>
        /// Use a custom store.
        /// </summary>
        /// <param name="builder">Builder.</param>
        /// <param name="factory">Store factory.  The container owns and disposes the store.</param>
        /// <returns>Builder.</returns>
        public static IOpenAuditLogBuilder UseStore(this IOpenAuditLogBuilder builder, Func<IServiceProvider, IAuditLogStore> factory)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            builder.Services.Replace(ServiceDescriptor.Singleton(factory));
            return builder;
        }

        private sealed class OpenAuditLogBuilder : IOpenAuditLogBuilder
        {
            public IServiceCollection Services { get; }

            internal OpenAuditLogBuilder(IServiceCollection services)
            {
                Services = services;
            }
        }
    }

    /// <summary>
    /// Builder returned by <see cref="OpenAuditLogServiceCollectionExtensions.AddOpenAuditLog(IServiceCollection, Action{AuditLogOptions})"/>.
    /// </summary>
    public interface IOpenAuditLogBuilder
    {
        /// <summary>
        /// Services.
        /// </summary>
        IServiceCollection Services { get; }
    }

    /// <summary>
    /// A target to add when the <see cref="AuditLog"/> singleton is created.
    /// </summary>
    public sealed class AuditLogTargetRegistration
    {
        /// <summary>
        /// Target factory.
        /// </summary>
        public Func<IServiceProvider, AuditLogTarget> Factory { get; }

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="factory">Target factory.</param>
        public AuditLogTargetRegistration(Func<IServiceProvider, AuditLogTarget> factory)
        {
            Factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }
    }
}
