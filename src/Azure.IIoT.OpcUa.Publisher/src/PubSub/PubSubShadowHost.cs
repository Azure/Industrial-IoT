// ------------------------------------------------------------
//  Copyright (c) Microsoft Corporation.  All rights reserved.
//  Licensed under the MIT License (MIT). See License.txt in the repo root for license information.
// ------------------------------------------------------------

namespace Azure.IIoT.OpcUa.Publisher.PubSub
{
    using Azure.IIoT.OpcUa.Publisher.Models;
    using Azure.IIoT.OpcUa.Core.Messaging;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.DependencyInjection.Extensions;
    using Microsoft.Extensions.Hosting;
    using Microsoft.Extensions.Logging;
    using Microsoft.Extensions.Options;
    using Opc.Ua;
    using Opc.Ua.PubSub.Application;
    using Opc.Ua.PubSub.DataSets;
    using Opc.Ua.PubSub.Encoding;
    using Opc.Ua.PubSub.Encoding.Json;
    using Opc.Ua.PubSub.MetaData;
    using Opc.Ua.PubSub.Transports;
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Hosts one application-wide, inert OPC UA PubSub runtime. It accepts
    /// public Publisher models and never exposes native runtime types.
    /// </summary>
    public interface IPubSubShadowHost
    {
        /// <summary>
        /// Replaces the standard runtime configuration from public Publisher
        /// writer group models. Native identifiers are committed only after
        /// the replacement succeeds.
        /// </summary>
        /// <param name="writerGroups">Writer groups to translate.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A task that completes after the replacement is committed.</returns>
        ValueTask ReplaceConfigurationAsync(IEnumerable<WriterGroupModel> writerGroups,
            CancellationToken cancellationToken = default);

    }

    /// <summary>
    /// Test-only compatibility control for an all-writer native keyframe.
    /// It is intentionally separate from the public shadow-host contract.
    /// </summary>
    internal interface IPubSubKeyFrameControl
    {
        ValueTask ForceKeyFrameAsync(string writerGroupId,
            string? dataSetWriterId = null,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Registers the isolated shadow PubSub host. Production enables it only
    /// when the preview native PubSub option is explicitly set.
    /// </summary>
    public static class PubSubShadowServiceCollectionEx
    {
        /// <summary>
        /// Registers one standard PubSub application, its durable identity
        /// registry, capture-only diagnostics bridge, and buffer seams.
        /// </summary>
        /// <param name="services">Service collection to register with.</param>
        /// <returns>The original service collection.</returns>
        public static IServiceCollection AddPubSubShadowHost(this IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);
            var registered = services.Any(descriptor =>
                descriptor.ServiceType == typeof(IPubSubShadowHost));

            services.AddOptions<PublisherOptions>();
            services.AddOptions<PubSubShadowCaptureOptions>();
            services.AddOptions<ManagedPubSubNotificationBufferOptions>();
            services.TryAddSingleton<IPubSubIdentityRegistryStore,
                FilePubSubIdentityRegistryStore>();
            services.TryAddSingleton<IPubSubIdentityRegistry, PubSubIdentityRegistry>();
            services.TryAddSingleton<PubSubConfigurationTranslator>();
            services.TryAddSingleton<PubSubShadowEncodingRegistry>();
            services.TryAddSingleton<PubSubShadowRuntimeStateProvider>();
            services.TryAddSingleton<IPubSubShadowRuntimeStateProvider>(
                provider => provider.GetRequiredService<PubSubShadowRuntimeStateProvider>());
            services.TryAddSingleton<InMemoryPubSubShadowCaptureSink>(provider =>
            {
                var options = provider.GetRequiredService<IOptions<PubSubShadowCaptureOptions>>();
                return new InMemoryPubSubShadowCaptureSink(options.Value.Capacity);
            });
            services.TryAddSingleton<IPubSubShadowCaptureSink>(
                provider => provider.GetRequiredService<InMemoryPubSubShadowCaptureSink>());
            services.TryAddSingleton<IPubSubShadowCaptureStore>(
                provider => provider.GetRequiredService<InMemoryPubSubShadowCaptureSink>());
            services.TryAddSingleton<ManagedPubSubNotificationBuffer>(provider =>
            {
                var options = provider.GetRequiredService<
                    IOptions<ManagedPubSubNotificationBufferOptions>>();
                return new ManagedPubSubNotificationBuffer(options.Value.Capacity);
            });
            services.TryAddSingleton<IManagedPubSubNotificationBuffer>(
                provider => provider.GetRequiredService<ManagedPubSubNotificationBuffer>());
            services.TryAddSingleton<IManagedPubSubEventBuffer>(
                provider => provider.GetRequiredService<ManagedPubSubNotificationBuffer>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<
                IManagedPubSubDataSourceProvider,
                ManagedPubSubNotificationDataSourceProvider>());
            services.TryAddSingleton<ManagedPubSubDataSetSourceRegistry>();
            services.TryAddSingleton<PubSubShadowHost>();
            services.TryAddSingleton<IPubSubShadowHost>(
                provider => provider.GetRequiredService<PubSubShadowHost>());
            services.TryAddSingleton<IPubSubKeyFrameControl>(
                provider => provider.GetRequiredService<PubSubShadowHost>());
            if (!registered)
            {
                services.AddSingleton<IHostedService>(
                    provider => provider.GetRequiredService<PubSubShadowHost>());
            }
            return services;
        }

        /// <summary>
        /// Registers the event-client transport for an explicit composition.
        /// Every writer group publishes through the supplied client.
        /// </summary>
        internal static IServiceCollection AddPubSubShadowEgressHost(
            this IServiceCollection services, IEventClient eventClient,
            Action<PubSubShadowEgressOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(eventClient);
            return services.AddPubSubShadowEgressHost(
                _ => new PubSubShadowSingleEventClientSelector(eventClient),
                configure is null ? null : (_, options) => configure(options));
        }

        /// <summary>
        /// Registers the event-client transport for an explicit composition.
        /// </summary>
        /// <param name="services">Service collection.</param>
        /// <param name="selectorFactory">Per writer group transport selector.</param>
        /// <param name="configure">Optional egress option configuration.</param>
        /// <returns>The original service collection.</returns>
        internal static IServiceCollection AddPubSubShadowEgressHost(
            this IServiceCollection services,
            Func<IServiceProvider, IPubSubShadowEventClientSelector> selectorFactory,
            Action<IServiceProvider, PubSubShadowEgressOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(selectorFactory);
            if (services.Any(descriptor =>
                descriptor.ServiceType == typeof(PubSubShadowEgressRegistration)))
            {
                throw new InvalidOperationException(
                    "The PubSub shadow egress transport is already registered.");
            }
            services.AddPubSubShadowHost();
            services.AddSingleton(provider =>
            {
                //
                // The options are built inside the factory so they can be
                // derived from configuration that is only bound once the
                // provider exists.
                //
                var options = new PubSubShadowEgressOptions();
                configure?.Invoke(provider, options);
                return new PubSubShadowEgressRegistration(
                    selectorFactory(provider), options,
                    provider.GetService<ILogger<PubSubShadowTombstoneQueue>>());
            });
            return services;
        }
    }

    internal sealed class PubSubShadowHost : IHostedService, IPubSubShadowHost,
        IPubSubKeyFrameControl,
        IDisposable, IAsyncDisposable
    {
        public PubSubShadowHost(IPubSubIdentityRegistry identityRegistry,
            PubSubConfigurationTranslator translator,
            PubSubShadowRuntimeStateProvider state,
            IServiceProvider services)
            : this(identityRegistry, translator, state,
                services.GetRequiredService<PubSubShadowEncodingRegistry>(),
                CreateApplication(services,
                    services.GetRequiredService<IPubSubShadowCaptureSink>(),
                    state, services.GetRequiredService<PubSubShadowEncodingRegistry>(),
                    out var configuration), configuration)
        {
            _publisherOptions = services.GetRequiredService<IOptions<PublisherOptions>>();
            _managedDataSources = services.GetRequiredService<
                ManagedPubSubDataSetSourceRegistry>();
            _egress = services.GetService<PubSubShadowEgressRegistration>();
            _logger = services.GetService<ILogger<PubSubShadowHost>>();
            //
            // Without an egress transport the host is a shadow: it accepts
            // configuration but must not publish. An egress registration is the
            // signal that this composition is expected to produce telemetry.
            //
            _translator.Activate = _egress is not null;
        }

        internal PubSubShadowHost(IPubSubIdentityRegistry identityRegistry,
            PubSubConfigurationTranslator translator,
            PubSubShadowRuntimeStateProvider state,
            IPubSubApplication application,
            PubSubConfigurationDataType configuration)
            : this(identityRegistry, translator, state, new PubSubShadowEncodingRegistry(),
                application, configuration)
        {
        }

        internal PubSubShadowHost(IPubSubIdentityRegistry identityRegistry,
            PubSubConfigurationTranslator translator,
            PubSubShadowRuntimeStateProvider state,
            PubSubShadowEncodingRegistry encodingRegistry,
            IPubSubApplication application,
            PubSubConfigurationDataType configuration,
            PubSubShadowEgressRegistration? egress = null)
        {
            _identityRegistry = identityRegistry ??
                throw new ArgumentNullException(nameof(identityRegistry));
            _translator = translator ?? throw new ArgumentNullException(nameof(translator));
            _state = state ?? throw new ArgumentNullException(nameof(state));
            _encodingRegistry = encodingRegistry ??
                throw new ArgumentNullException(nameof(encodingRegistry));
            _application = application ?? throw new ArgumentNullException(nameof(application));
            _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            _egress = egress;
            if (egress is not null)
            {
                _translator.Activate = true;
            }
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_started)
                {
                    return;
                }

                await _application.StartAsync(cancellationToken).ConfigureAwait(false);
                _started = true;
                _state.Started();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_started)
                {
                    return;
                }

                await _application.StopAsync(cancellationToken).ConfigureAwait(false);
                _started = false;
                _state.Stopped();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask ReplaceConfigurationAsync(
            IEnumerable<WriterGroupModel> writerGroups,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(writerGroups);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                //
                // Separated before anything downstream sees the groups, so the
                // translator, the egress settings and the data sources all
                // agree on what a writer group is. A routing mode puts writers
                // with different topics in one group, which a native group -
                // one network message, one topic - cannot represent.
                //
                var groups = WriterGroupDestinationSplitter.Split(
                    writerGroups.ToArray());
                await using var transaction = await _identityRegistry.BeginAsync(cancellationToken)
                    .ConfigureAwait(false);
                var translation = _translator.TranslateWithEncodingRegistry(groups, transaction);
                var replacement = translation.Configuration;
                var previousGeneration = _encodingRegistry.ActiveGeneration;
                await using var previousEgress = _egress?.Settings.AcquireSnapshot();
                await using var sourceTransaction = _managedDataSources is null
                    ? null
                    : await _managedDataSources.PrepareAsync(groups, cancellationToken)
                        .ConfigureAwait(false);
                var wasStarted = _started;
                var stopped = false;
                var replaced = false;
                var encodingsReplaced = false;
                var egressReplaced = false;
                var committed = false;
                var egressGeneration = 0L;
                var tombstones = Array.Empty<RetainedMetaDataTombstone>();
                var reactivations = new List<PubSubShadowTombstoneReactivation>();
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    sourceTransaction?.Install();
                    if (_egress is not null)
                    {
                        await _egress.Settings.ReplaceAsync(groups, _publisherOptions?.Value
                            ?? new PublisherOptions(), _egress.Options, cancellationToken)
                            .ConfigureAwait(false);
                        egressReplaced = true;
                        tombstones = GetRemovedMetaDataTopics(_configuration, previousEgress?.Settings,
                            replacement, _egress.Settings.Snapshot());
                        foreach (var tombstone in tombstones)
                        {
                            //
                            // Checked against what a tombstone actually needs,
                            // not against the telemetry requirements of the
                            // writer it belongs to. An empty retained message
                            // needs a topic and retain; content type and custom
                            // properties annotate a body it does not have, and
                            // demanding them refused the whole configuration
                            // replacement on MQTT 3.1.1, which has neither.
                            //
                            EventClientPubSubTransportFactory.ValidateTombstoneCapability(
                                tombstone.Settings.EventClient);
                            EventClientPubSubTransportFactory.ValidateCapabilities(
                                tombstone.Settings.EventClient,
                                EventClientCapabilities.Payload
                                    | EventClientCapabilities.Topic
                                    | EventClientCapabilities.Retain);
                        }
                        egressGeneration = _egress.Tombstones.NextGeneration();
                        foreach (var topic in GetRetainedMetaDataTopics(replacement,
                            _egress.Settings.Snapshot()))
                        {
                            var reactivation = await _egress.Tombstones
                                .ReactivateAsync(topic, egressGeneration)
                                .ConfigureAwait(false);
                            if (reactivation is not null)
                            {
                                reactivations.Add(reactivation);
                            }
                        }
                    }
                    if (wasStarted)
                    {
                        await _application.StopAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                        stopped = true;
                    }
                    var statusCodes = await _application.ReplaceConfigurationAsync(replacement,
                        CancellationToken.None).ConfigureAwait(false);
                    replaced = true;
                    foreach (var statusCode in statusCodes)
                    {
                        if (!StatusCode.IsGood(statusCode))
                        {
                            throw new InvalidOperationException(
                                "The standard PubSub runtime rejected a configuration change.");
                        }
                    }

                    _encodingRegistry.Replace(translation.Encodings);
                    encodingsReplaced = true;
                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    if (wasStarted)
                    {
                        await _application.StartAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    if (sourceTransaction is not null)
                    {
                        await sourceTransaction.CommitAsync().ConfigureAwait(false);
                    }
                    _configuration = replacement;
                    committed = true;
                    _state.Replaced(replacement.Connections.Count,
                        CountDataSetWriters(replacement));
                    foreach (var tombstone in tombstones)
                    {
                        _egress!.Tombstones.Persist(tombstone.Settings, tombstone.Topic,
                            egressGeneration);
                    }
                }
                catch (Exception exception)
                {
                    if (committed)
                    {
                        _state.Failed(exception);
                        throw;
                    }
                    foreach (var reactivation in reactivations)
                    {
                        _egress?.Tombstones.Restore(reactivation);
                    }
                    // Rollback creates native connections too: restore their
                    // lookup state before asking the runtime to recreate them.
                    if (encodingsReplaced)
                    {
                        _encodingRegistry.Restore(previousGeneration);
                    }
                    Exception? cleanupFailure = null;
                    if (egressReplaced && previousEgress is not null)
                    {
                        try
                        {
                            await _egress!.Settings.RestoreAsync(previousEgress.Settings)
                                .ConfigureAwait(false);
                        }
                        catch (Exception cleanupException)
                        {
                            // Lookup state is restored before retired roots are
                            // released. Cleanup must not prevent the old runtime
                            // from being restored and restarted.
                            cleanupFailure = cleanupException;
                        }
                    }
                    var updateFailure = cleanupFailure is null ? exception :
                        new AggregateException(
                            "The PubSub configuration update and candidate cleanup failed.",
                            exception, cleanupFailure);
                    if (replaced)
                    {
                        try
                        {
                            var rollbackStatus = await _application.ReplaceConfigurationAsync(
                                _configuration, CancellationToken.None).ConfigureAwait(false);
                            EnsureSuccessfulReplacement(rollbackStatus);
                        }
                        catch (Exception rollbackException)
                        {
                            _state.Failed(rollbackException);
                            throw new PubSubShadowRollbackException(updateFailure, rollbackException);
                        }
                    }
                    if (stopped && wasStarted)
                    {
                        try
                        {
                            await _application.StartAsync(CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                        catch (Exception restartException)
                        {
                            _state.Failed(restartException);
                            throw new PubSubShadowRollbackException(updateFailure, restartException);
                        }
                    }
                    _state.Failed(updateFailure);
                    if (cleanupFailure is not null)
                    {
                        throw updateFailure;
                    }
                    throw;
                }
                finally
                {
                    await Task.WhenAll(reactivations.Select(reactivation =>
                        reactivation.DisposeAsync().AsTask())).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask ForceKeyFrameAsync(string writerGroupId,
            string? dataSetWriterId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(writerGroupId))
            {
                throw new ArgumentException("A writer group identifier is required.",
                    nameof(writerGroupId));
            }
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_started)
                {
                    throw new InvalidOperationException(
                        "The shadow host must be running to force a native keyframe.");
                }
                var connectionName = "shadow-" + writerGroupId;
                var connection = _application.Connections.SingleOrDefault(candidate =>
                    string.Equals(candidate.Name, connectionName, StringComparison.Ordinal));
                if (connection is null || connection.WriterGroups.Count != 1
                    || connection.WriterGroups[0] is not Opc.Ua.PubSub.Groups.WriterGroup group)
                {
                    throw new InvalidOperationException(
                        $"The native writer group '{writerGroupId}' is not available.");
                }
                if (dataSetWriterId is not null)
                {
                    var nativeId = await _identityRegistry.TryGetIdAsync(
                        "data-set-writer", dataSetWriterId, cancellationToken).ConfigureAwait(false);
                    var found = false;
                    for (var index = 0; nativeId is not null
                        && index < group.DataSetWriters.Count; index++)
                    {
                        if (group.DataSetWriters[index].DataSetWriterId == nativeId.Value)
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        throw new ArgumentException(
                            $"Data set writer '{dataSetWriterId}' is not in writer group '{writerGroupId}'.",
                            nameof(dataSetWriterId));
                    }
                }

                // The stack has no public force-keyframe operation. Replacing the
                // same native configuration resets its per-writer snapshot state;
                // the first explicit PublishOnceAsync is therefore a complete,
                // native keyframe for every writer in the group.
                _managedDataSources?.RequestKeyFrame();
                await _application.StopAsync(CancellationToken.None).ConfigureAwait(false);
                var statusCodes = await _application.ReplaceConfigurationAsync(_configuration,
                    CancellationToken.None).ConfigureAwait(false);
                EnsureSuccessfulReplacement(statusCodes);
                await _application.StartAsync(CancellationToken.None).ConfigureAwait(false);

                connection = _application.Connections.Single(candidate =>
                    string.Equals(candidate.Name, connectionName, StringComparison.Ordinal));
                group = connection.WriterGroups[0] as Opc.Ua.PubSub.Groups.WriterGroup
                    ?? throw new InvalidOperationException(
                        "The native PubSub writer group does not expose PublishOnceAsync.");
                await group.EnableAsync(cancellationToken).ConfigureAwait(false);
                await group.PublishOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Tear the host down when the container is disposed synchronously.
        /// </summary>
        /// <remarks>
        /// A service provider refuses to dispose synchronously if anything it
        /// owns is async-only, so declaring only <see cref="IAsyncDisposable"/>
        /// makes every synchronous container teardown throw. That is not the
        /// hosted path - <c>Host</c> forwards its disposal to the asynchronous
        /// one - but it is what an embedder building its own provider does,
        /// and it is what the container validation tests do. The sink already
        /// carries both for the same reason.
        /// </remarks>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            //
            // Blocking here is safe because teardown does not post back to a
            // captured context: StopAsync and the application's own disposal
            // are both ConfigureAwait(false) throughout. It is bounded because
            // it is not safe to block forever - the lifecycle gate can be held
            // by a configuration replacement, and a send in flight can be
            // waiting on a broker that has stopped answering. A shutdown that
            // gives up and logs beats a shutdown that hangs.
            //
            if (!DisposeCoreAsync().AsTask().Wait(kDisposeTimeout))
            {
                _logger?.PubSubShadowHostDisposeTimedOut(kDisposeTimeout);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            try
            {
                await DisposeCoreAsync().AsTask().WaitAsync(kDisposeTimeout)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger?.PubSubShadowHostDisposeTimedOut(kDisposeTimeout);
            }
        }

        private async ValueTask DisposeCoreAsync()
        {
            try
            {
                try
                {
                    await StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    await _application.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    if (_egress is not null)
                    {
                        await _egress.Settings.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    _gate.Dispose();
                }
            }
        }

        /// <summary>
        /// How long shutdown waits for the host to stop before giving up. The
        /// sink uses the same bound for the same reason.
        /// </summary>
        private static readonly TimeSpan kDisposeTimeout = TimeSpan.FromSeconds(5);

        private static IPubSubApplication CreateApplication(IServiceProvider services,
            IPubSubShadowCaptureSink captureSink, PubSubShadowRuntimeStateProvider state,
            PubSubShadowEncodingRegistry encodingRegistry,
            out PubSubConfigurationDataType configuration)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(captureSink);
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(encodingRegistry);
            configuration = PubSubConfigurationTranslator.CreateEmpty();
            var egress = services.GetService<PubSubShadowEgressRegistration>();
            var sources = services.GetRequiredService<ManagedPubSubDataSetSourceRegistry>();
            var builder = new PubSubApplicationBuilder(new ServiceProviderTelemetryContext(services))
                .WithApplicationId("azure-iiot-publisher-shadow")
                .UseConfiguration(configuration)
                .AddEncoder(new ShadowJsonEncoder(encodingRegistry, sources: sources))
                .AddEncoder(new ShadowUadpEncoder(encodingRegistry))
                .AddDecoder(new Opc.Ua.PubSub.Encoding.Json.JsonDecoder())
                .AddDecoder(new Opc.Ua.PubSub.Encoding.Uadp.UadpDecoder())
                .WithDataSetSourceProvider(sources);
            if (egress is null)
            {
                builder
                    .AddTransportFactory(new NoEgressPubSubTransportFactory(
                        Profiles.PubSubMqttJsonTransport, PubSubShadowEncoding.Json,
                        captureSink, state, encodingRegistry))
                    .AddTransportFactory(new NoEgressPubSubTransportFactory(
                        Profiles.PubSubUdpUadpTransport, PubSubShadowEncoding.Uadp,
                        captureSink, state));
            }
            else
            {
                builder
                    .AddTransportFactory(new EventClientPubSubTransportFactory(
                        Profiles.PubSubMqttJsonTransport,
                        egress.Settings, egress.Options))
                    .AddTransportFactory(new EventClientPubSubTransportFactory(
                        Profiles.PubSubUdpUadpTransport,
                        egress.Settings, egress.Options));
            }
            return builder.Build();
        }

        private static int CountDataSetWriters(PubSubConfigurationDataType configuration)
        {
            var count = 0;
            foreach (var connection in configuration.Connections)
            {
                foreach (var writerGroup in connection.WriterGroups)
                {
                    count += writerGroup.DataSetWriters.Count;
                }
            }
            return count;
        }

        private static RetainedMetaDataTombstone[] GetRemovedMetaDataTopics(
            PubSubConfigurationDataType previous,
            Dictionary<string, PubSubShadowEgressSettings>? previousSettings,
            PubSubConfigurationDataType replacement,
            Dictionary<string, PubSubShadowEgressSettings> replacementSettings)
        {
            if (previousSettings is null)
            {
                return [];
            }
            var activeTopics = new Dictionary<string, List<PubSubShadowEgressSettings>>(
                StringComparer.Ordinal);
            foreach (var connection in replacement.Connections)
            {
                if (!replacementSettings.TryGetValue(connection.Name ?? string.Empty,
                    out var settings))
                {
                    continue;
                }
                foreach (var topic in EventClientPubSubTransportFactory
                    .CreateMetadataRouting(connection, settings).ByTopic)
                {
                    if (!activeTopics.TryGetValue(topic.Key, out var active))
                    {
                        active = [];
                        activeTopics.Add(topic.Key, active);
                    }
                    active.Add(topic.Value);
                }
            }

            var removed = new List<RetainedMetaDataTombstone>();
            foreach (var connection in previous.Connections)
            {
                if (!previousSettings.TryGetValue(connection.Name ?? string.Empty,
                    out var settings))
                {
                    continue;
                }
                foreach (var entry in EventClientPubSubTransportFactory
                    .CreateMetadataRouting(connection, settings).ByTopic)
                {
                    if (entry.Value.Retain
                        && (!activeTopics.TryGetValue(entry.Key, out var active)
                            || !active.Any(settings => settings.Retain)))
                    {
                        removed.Add(new RetainedMetaDataTombstone(entry.Key, entry.Value));
                    }
                }
            }
            return [.. removed];
        }

        private static HashSet<string> GetRetainedMetaDataTopics(
            PubSubConfigurationDataType configuration,
            Dictionary<string, PubSubShadowEgressSettings> settings)
        {
            var topics = new HashSet<string>(StringComparer.Ordinal);
            foreach (var connection in configuration.Connections)
            {
                if (!settings.TryGetValue(connection.Name ?? string.Empty,
                    out var egress))
                {
                    continue;
                }
                foreach (var route in EventClientPubSubTransportFactory
                    .CreateMetadataRouting(connection, egress).ByTopic)
                {
                    if (route.Value.Retain)
                    {
                        _ = topics.Add(route.Key);
                    }
                }
            }
            return topics;
        }

        private static void EnsureSuccessfulReplacement(ArrayOf<StatusCode> statusCodes)
        {
            foreach (var statusCode in statusCodes)
            {
                if (!StatusCode.IsGood(statusCode))
                {
                    throw new InvalidOperationException(
                        "The standard PubSub runtime rejected a configuration change.");
                }
            }
        }

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly IPubSubIdentityRegistry _identityRegistry;
        private readonly PubSubConfigurationTranslator _translator;
        private readonly PubSubShadowRuntimeStateProvider _state;
        private readonly PubSubShadowEncodingRegistry _encodingRegistry;
        private readonly IPubSubApplication _application;
        private IOptions<PublisherOptions>? _publisherOptions;
        private ManagedPubSubDataSetSourceRegistry? _managedDataSources;
        private PubSubShadowEgressRegistration? _egress;
        private ILogger? _logger;
        private PubSubConfigurationDataType _configuration;
        private bool _started;
        private int _disposed;
    }

    /// <summary>
    /// Source-generated logging definitions for the PubSub shadow host
    /// </summary>
    internal static partial class PubSubShadowHostLogging
    {
        private const int EventClass = 770;

        [LoggerMessage(EventId = EventClass + 1, Level = LogLevel.Warning,
            Message = "The native PubSub host did not stop within {Timeout}. Shutdown " +
            "continues without it - a configuration update or an unanswered send may " +
            "still have been in flight.")]
        public static partial void PubSubShadowHostDisposeTimedOut(this ILogger logger,
            TimeSpan timeout);
    }

    internal sealed class PubSubShadowRollbackException : Exception
    {
        public PubSubShadowRollbackException(Exception updateException,
            Exception rollbackException)
            : base("The shadow PubSub update and its native runtime rollback failed.",
                new AggregateException(updateException, rollbackException))
        {
        }
    }

    internal sealed record class RetainedMetaDataTombstone(string Topic,
        PubSubShadowEgressSettings Settings);

    internal sealed class PubSubShadowConfigurationTranslation
    {
        public PubSubShadowConfigurationTranslation(PubSubConfigurationDataType configuration,
            PubSubShadowEncodingRegistrySnapshot encodings)
        {
            Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            Encodings = encodings ?? throw new ArgumentNullException(nameof(encodings));
        }

        public PubSubConfigurationDataType Configuration { get; }

        public PubSubShadowEncodingRegistrySnapshot Encodings { get; }
    }

    /// <summary>
    /// The message header members and content masks a writer group's messages
    /// must carry. The native writer group builds its messages without them, so
    /// the Publisher stamps them on immediately before encoding.
    /// </summary>
    internal sealed record class PubSubShadowMessageProfile
    {
        public required uint NetworkMessageContentMask { get; init; }
        public required string WriterGroupName { get; init; }
        public required Uuid DataSetClassId { get; init; }
        public required IReadOnlyDictionary<ushort, PubSubShadowWriterProfile> Writers { get; init; }
    }

    /// <summary>
    /// The per data set writer members a message must carry.
    /// </summary>
    internal sealed record class PubSubShadowWriterProfile
    {
        public required string DataSetName { get; init; }
        public required uint DataSetMessageContentMask { get; init; }
        public required string DataSetWriterName { get; init; }
    }

    internal sealed class PubSubShadowEncodingRegistrySnapshot
    {
        public void Add(string connectionName, ushort writerGroupId,
            PubSubShadowEncoding encoding, PubSubShadowMessageProfile? profile = null)
        {
            if (string.IsNullOrWhiteSpace(connectionName))
            {
                throw new ArgumentException("A connection name is required.", nameof(connectionName));
            }
            if (writerGroupId == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(writerGroupId));
            }
            if (!_connectionEncodings.TryAdd(connectionName, encoding)
                || !_writerGroupEncodings.TryAdd(writerGroupId, encoding))
            {
                throw new ArgumentException(
                    "A shadow PubSub encoding marker already exists for this connection or writer group.");
            }
            if (profile is not null)
            {
                _writerGroupProfiles[writerGroupId] = profile;
            }
        }

        internal bool TryGetWriterGroupProfile(ushort writerGroupId,
            out PubSubShadowMessageProfile? profile)
        {
            return _writerGroupProfiles.TryGetValue(writerGroupId, out profile);
        }

        /// <summary>
        /// Gets the single message profile in use, when every writer group in
        /// this generation shares one. A JSON network message only carries a
        /// writer group identity when the content mask asks for it, so an
        /// unambiguous generation must still resolve.
        /// </summary>
        /// <param name="profile"></param>
        internal bool TryGetUnambiguousProfile(out PubSubShadowMessageProfile? profile)
        {
            profile = null;
            if (_writerGroupProfiles.Count != 1)
            {
                return false;
            }
            foreach (var candidate in _writerGroupProfiles.Values)
            {
                profile = candidate;
            }
            return true;
        }

        internal bool TryGetConnectionEncoding(string connectionName,
            out PubSubShadowEncoding encoding)
        {
            return _connectionEncodings.TryGetValue(connectionName, out encoding);
        }

        internal bool TryGetWriterGroupEncoding(ushort writerGroupId,
            out PubSubShadowEncoding encoding)
        {
            return _writerGroupEncodings.TryGetValue(writerGroupId, out encoding);
        }

        /// <summary>
        /// Gets the single encoding in use, when every writer group in this
        /// generation shares one. A JSON network message only carries a writer
        /// group identity when the content mask asks for it, so an unambiguous
        /// generation must still resolve.
        /// </summary>
        /// <param name="encoding"></param>
        internal bool TryGetUnambiguousEncoding(out PubSubShadowEncoding encoding)
        {
            encoding = default;
            var first = true;
            foreach (var candidate in _writerGroupEncodings.Values)
            {
                if (first)
                {
                    encoding = candidate;
                    first = false;
                    continue;
                }
                if (candidate != encoding)
                {
                    return false;
                }
            }
            return !first;
        }

        internal PubSubShadowEncodingRegistrySnapshot Clone()
        {
            var copy = new PubSubShadowEncodingRegistrySnapshot();
            foreach (var entry in _connectionEncodings)
            {
                copy._connectionEncodings.Add(entry.Key, entry.Value);
            }
            foreach (var entry in _writerGroupEncodings)
            {
                copy._writerGroupEncodings.Add(entry.Key, entry.Value);
            }
            foreach (var entry in _writerGroupProfiles)
            {
                copy._writerGroupProfiles.Add(entry.Key, entry.Value);
            }
            return copy;
        }

        private readonly Dictionary<string, PubSubShadowEncoding> _connectionEncodings =
            new(StringComparer.Ordinal);
        private readonly Dictionary<ushort, PubSubShadowEncoding> _writerGroupEncodings = [];
        private readonly Dictionary<ushort, PubSubShadowMessageProfile> _writerGroupProfiles = [];
    }

    internal sealed class PubSubShadowEncodingMarker
    {
        public PubSubShadowEncodingMarker(PubSubShadowEncodingGeneration? generation,
            PubSubShadowEncoding encoding, PubSubShadowMessageProfile? profile = null)
        {
            Generation = generation;
            Encoding = encoding;
            Profile = profile;
        }

        public PubSubShadowEncodingGeneration? Generation { get; }

        public PubSubShadowEncoding Encoding { get; }

        /// <summary>
        /// Gets the header members and content masks the writer group's
        /// messages must carry, when the generation resolved one.
        /// </summary>
        public PubSubShadowMessageProfile? Profile { get; }
    }

    internal sealed class PubSubShadowEncodingGeneration
    {
        public PubSubShadowEncodingGeneration(long id,
            PubSubShadowEncodingRegistrySnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            Id = id;
            _snapshot = snapshot.Clone();
        }

        public long Id { get; }

        public PubSubShadowEncodingMarker ResolveForWriterGroup(ushort? writerGroupId)
        {
            if (writerGroupId is not { } id)
            {
                //
                // The message only carries a writer group identity when the
                // configured content mask includes it, which the standard
                // PubSub profile does not. Fall back to the generation's
                // encoding when it is unambiguous.
                //
                if (_snapshot.TryGetUnambiguousEncoding(out var single))
                {
                    _ = _snapshot.TryGetUnambiguousProfile(out var singleProfile);
                    return new PubSubShadowEncodingMarker(this, single, singleProfile);
                }
                throw new InvalidOperationException(
                    "The JSON NetworkMessage does not carry a writer group identity " +
                    "and this configuration uses more than one encoding, so the " +
                    "encoding cannot be resolved. Include WriterGroupId in the " +
                    "network message content mask.");
            }
            if (_snapshot.TryGetWriterGroupEncoding(id, out var encoding))
            {
                _ = _snapshot.TryGetWriterGroupProfile(id, out var profile);
                return new PubSubShadowEncodingMarker(this, encoding, profile);
            }
            throw new InvalidOperationException(
                $"No shadow PubSub encoding marker exists for writer group '{id}'.");
        }

        public PubSubShadowEncodingMarker ResolveForConnection(
            PubSubConnectionDataType connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            var connectionName = connection.Name ?? string.Empty;
            if (!_snapshot.TryGetConnectionEncoding(connectionName, out var encoding))
            {
                throw new InvalidOperationException(
                    $"No shadow PubSub encoding marker exists for connection '{connectionName}'.");
            }
            foreach (var writerGroup in connection.WriterGroups)
            {
                if (!_snapshot.TryGetWriterGroupEncoding(writerGroup.WriterGroupId,
                    out var writerGroupEncoding)
                    || writerGroupEncoding != encoding)
                {
                    throw new InvalidOperationException(
                        $"The shadow PubSub encoding markers for connection '{connectionName}' disagree.");
                }
            }
            return new PubSubShadowEncodingMarker(this, encoding);
        }

        private readonly PubSubShadowEncodingRegistrySnapshot _snapshot;
    }

    internal sealed class PubSubShadowEncodingRegistry
    {
        public PubSubShadowEncodingGeneration ActiveGeneration
        {
            get
            {
                lock (_gate)
                {
                    return _activeGeneration;
                }
            }
        }

        public void Replace(PubSubShadowEncodingRegistrySnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            lock (_gate)
            {
                _activeGeneration = new PubSubShadowEncodingGeneration(
                    checked(++_nextGeneration), snapshot);
            }
        }

        public void Restore(PubSubShadowEncodingGeneration generation)
        {
            ArgumentNullException.ThrowIfNull(generation);
            lock (_gate)
            {
                _activeGeneration = generation;
            }
        }

        private readonly Lock _gate = new();
        private long _nextGeneration;
        private PubSubShadowEncodingGeneration _activeGeneration = new(0, new());
    }

    internal interface IPubSubShadowEncodingObserver
    {
        ValueTask BeforeEncodeAsync(PubSubShadowEncodingMarker marker,
            PubSubNetworkMessage networkMessage,
            CancellationToken cancellationToken = default);
    }

    internal static class PubSubShadowMessageEx
    {
        /// <summary>
        /// A network message that carries no field is nothing to publish. The
        /// native runtime samples on its own timer and produces a message
        /// whether or not the sources had data, while the writer path only
        /// publishes when a notification arrived. Left unsuppressed the
        /// difference reaches every consumer as an empty key frame the writer
        /// path never emits.
        /// </summary>
        /// <remarks>
        /// A metadata announcement carries no field by definition and is never
        /// suppressed. It must be recognised by its type rather than by the
        /// base <see cref="PubSubNetworkMessage.MetaData"/> property, because
        /// the runtime's metadata publisher populates only the message's own
        /// payload property and leaves the base one null.
        /// <para>
        /// A keep alive the Publisher asked for is not suppressed either,
        /// because it arrives carrying the source's retained fields. The
        /// encoder writes no payload for a keep alive, so they never reach the
        /// wire; they are what distinguishes a requested keep alive from the
        /// empty message the runtime's own idle timer produces, which this
        /// still suppresses.
        /// </para>
        /// </remarks>
        /// <param name="networkMessage"></param>
        public static bool CarriesNothing(this PubSubNetworkMessage networkMessage)
        {
            if (networkMessage.MetaData is not null ||
                networkMessage is Opc.Ua.PubSub.Encoding.Json.JsonMetaDataMessage or
                    Opc.Ua.PubSub.Encoding.Uadp.UadpDiscoveryResponseMessage)
            {
                return false;
            }
            foreach (var dataSetMessage in networkMessage.DataSetMessages)
            {
                if (dataSetMessage.Fields.Count != 0)
                {
                    return false;
                }
            }
            return true;
        }
    }

    internal sealed class ShadowJsonEncoder : INetworkMessageEncoder
    {        public ShadowJsonEncoder(PubSubShadowEncodingRegistry encodings,
            IPubSubShadowEncodingObserver? observer = null, IDataSetSourceProvider? sources = null)
        {
            _encodings = encodings ?? throw new ArgumentNullException(nameof(encodings));
            _observer = observer;
            _sources = sources;
        }

        public string TransportProfileUri => Profiles.PubSubMqttJsonTransport;

        public int EstimatedHeaderOverhead => _compact.EstimatedHeaderOverhead;

        public async ValueTask<ReadOnlyMemory<byte>> EncodeAsync(PubSubNetworkMessage networkMessage,
            PubSubNetworkMessageContext context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(networkMessage);
            if (networkMessage.CarriesNothing())
            {
                return ReadOnlyMemory<byte>.Empty;
            }
            var marker = _encodings.ActiveGeneration.ResolveForWriterGroup(
                networkMessage.WriterGroupId);
            if (_observer is not null)
            {                await _observer.BeforeEncodeAsync(marker, networkMessage, cancellationToken)
                    .ConfigureAwait(false);
            }
            networkMessage = ApplyProfile(networkMessage, marker.Profile);
            return marker.Encoding switch
            {
                PubSubShadowEncoding.Json or PubSubShadowEncoding.JsonGzip =>
                    await _compact.EncodeAsync(networkMessage, context, cancellationToken)
                        .ConfigureAwait(false),
                PubSubShadowEncoding.JsonReversible or PubSubShadowEncoding.JsonReversibleGzip =>
                    await EncodeVerboseAsync(networkMessage, marker.Profile, context, cancellationToken)
                        .ConfigureAwait(false),
                _ => throw new InvalidOperationException(
                    $"Shadow JSON encoder cannot encode '{marker.Encoding}' messages.")
            };
        }

        private async ValueTask<ReadOnlyMemory<byte>> EncodeVerboseAsync(
            PubSubNetworkMessage message, PubSubShadowMessageProfile? profile,
            PubSubNetworkMessageContext context, CancellationToken cancellationToken)
        {
            if (message is JsonMetaDataMessage announcement)
            {
                var metaData = announcement.MetaDataPayload ?? announcement.MetaData;
                return await _verbose.EncodeAsync(message,
                    WithNamespaces(context, metaData?.Namespaces ?? []), cancellationToken)
                    .ConfigureAwait(false);
            }
            if (message is not Opc.Ua.PubSub.Encoding.Json.JsonNetworkMessage json ||
                json.DataSetMessages.Count == 0)
            {
                return await _verbose.EncodeAsync(message, context, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (json.DataSetMessages.Count == 1)
            {
                return await _verbose.EncodeAsync(json, WithNamespaces(context,
                    GetNamespaces(json, json.DataSetMessages[0], profile, context)),
                    cancellationToken).ConfigureAwait(false);
            }
            var namespaces = new ArrayOf<string>[json.DataSetMessages.Count];
            for (var i = 0; i < namespaces.Length; i++)
            {
                namespaces[i] = GetNamespaces(json, json.DataSetMessages[i], profile, context);
            }
            if (json.SingleMessageMode ||
                (json.ContentMask & JsonNetworkMessageContentMask.SingleDataSetMessage) != 0)
            {
                return await _verbose.EncodeAsync(json, context, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (namespaces.All(table => table.Span.SequenceEqual(namespaces[0].Span)))
            {
                return await _verbose.EncodeAsync(json, WithNamespaces(context, namespaces[0]),
                    cancellationToken).ConfigureAwait(false);
            }

            // The SDK accepts one namespace table per encoding call. Encode each
            // entry with its own table, then keep the original network envelope.
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            using var first = await EncodeEntryAsync(0).ConfigureAwait(false);
            if (first.RootElement.ValueKind == JsonValueKind.Array)
            {
                await WriteMessagesAsync(first.RootElement).ConfigureAwait(false);
            }
            else
            {
                writer.WriteStartObject();
                foreach (var member in first.RootElement.EnumerateObject())
                {
                    if (member.NameEquals("Messages"))
                    {
                        writer.WritePropertyName("Messages");
                        await WriteMessagesAsync(member.Value).ConfigureAwait(false);
                    }
                    else
                    {
                        member.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            writer.Flush();
            return buffer.WrittenMemory;

            async ValueTask<JsonDocument> EncodeEntryAsync(int index)
            {
                var entry = json with { DataSetMessages = [json.DataSetMessages[index]] };
                var encoded = await _verbose.EncodeAsync(entry, WithNamespaces(context,
                    namespaces[index]), cancellationToken).ConfigureAwait(false);
                return JsonDocument.Parse(encoded);
            }

            async ValueTask WriteMessagesAsync(JsonElement firstMessages)
            {
                writer.WriteStartArray();
                firstMessages[0].WriteTo(writer);
                for (var i = 1; i < namespaces.Length; i++)
                {
                    using var entry = await EncodeEntryAsync(i).ConfigureAwait(false);
                    var entries = entry.RootElement.ValueKind == JsonValueKind.Array
                        ? entry.RootElement : entry.RootElement.GetProperty("Messages");
                    entries[0].WriteTo(writer);
                }
                writer.WriteEndArray();
            }
        }

        private ArrayOf<string> GetNamespaces(Opc.Ua.PubSub.Encoding.Json.JsonNetworkMessage message,
            PubSubDataSetMessage dataSet, PubSubShadowMessageProfile? profile,
            PubSubNetworkMessageContext context)
        {
            if (profile is not null &&
                profile.Writers.TryGetValue(dataSet.DataSetWriterId, out var writer) &&
                _sources?.TryGetSource(writer.DataSetName, out var source) == true)
            {
                return source is ManagedPubSubDataSetSource managed
                    ? managed.NamespaceUris : source.BuildMetaData()?.Namespaces ?? [];
            }
            if (message.DataSetMessages.Count == 1 && message.MetaData is { } metaData)
            {
                return metaData.Namespaces;
            }
            var key = new DataSetMetaDataKey(message.PublisherId, message.WriterGroupId ?? 0,
                dataSet.DataSetWriterId, message.DataSetClassId, dataSet.MetaDataVersion.MajorVersion);
            var match = context.MetaDataRegistry.TryGet(in key, out var registered);
            return match is MetaDataMatchResult.Match or MetaDataMatchResult.MinorVersionMismatch
                ? registered?.Namespaces ?? [] : [];
        }

        private static PubSubNetworkMessageContext WithNamespaces(
            PubSubNetworkMessageContext context, ArrayOf<string> namespaces)
        {
            if (namespaces.Count <= 1)
            {
                return context;
            }
            var stackContext = new ServiceMessageContext(context.MessageContext,
                context.MessageContext.Telemetry)
            {
                NamespaceUris = new NamespaceTable(namespaces.ToArray())
            };
            return new PubSubNetworkMessageContext(stackContext, context.MetaDataRegistry,
                context.Diagnostics, context.TimeProvider, context.UadpActionFieldEncoding);
        }

        /// <summary>
        /// Stamps the configured header members and content masks onto the
        /// message. The native writer group builds a JSON message without them,
        /// so without this every messaging mode emits the same envelope and the
        /// network message header members never appear.
        /// </summary>
        /// <param name="networkMessage">Message about to be encoded.</param>
        /// <param name="profile">Profile resolved for its writer group.</param>
        private static PubSubNetworkMessage ApplyProfile(
            PubSubNetworkMessage networkMessage, PubSubShadowMessageProfile? profile)
        {
            if (profile is null ||
                networkMessage is not Opc.Ua.PubSub.Encoding.Json.JsonNetworkMessage json)
            {
                return networkMessage;
            }
            var dataSetMessages = json.DataSetMessages;
            if (dataSetMessages.Count != 0)
            {
                var stamped = new List<PubSubDataSetMessage>(dataSetMessages.Count);
                foreach (var dataSetMessage in dataSetMessages)
                {
                    stamped.Add(dataSetMessage is
                        Opc.Ua.PubSub.Encoding.Json.JsonDataSetMessage jsonDataSet &&
                        profile.Writers.TryGetValue(jsonDataSet.DataSetWriterId, out var writer)
                        ? jsonDataSet with
                        {
                            //
                            // The name is empty in compatibility mode, where
                            // the writer path carries it in DataSetWriterId
                            // instead and never emits this member. The encoder
                            // only writes it when a non-empty name is present,
                            // so withholding it there reproduces that, and
                            // supplying it in standards compliant mode
                            // reproduces the member the writer path emits.
                            //
                            DataSetWriterName = writer.DataSetWriterName,
                            ContentMask = (JsonDataSetMessageContentMask)
                                writer.DataSetMessageContentMask
                        }
                        : dataSetMessage);
                }
                json = json with { DataSetMessages = stamped };
            }
            return json with
            {
                ContentMask = (JsonNetworkMessageContentMask)profile.NetworkMessageContentMask,
                MessageId = Guid.NewGuid().ToString(),
                WriterGroupName = profile.WriterGroupName,
                DataSetClassId = profile.DataSetClassId
            };
        }

        private readonly PubSubShadowEncodingRegistry _encodings;
        private readonly IPubSubShadowEncodingObserver? _observer;
        private readonly IDataSetSourceProvider? _sources;
        private readonly Opc.Ua.PubSub.Encoding.Json.JsonEncoder _compact =
            new(JsonEncodingMode.Compact);
        private readonly Opc.Ua.PubSub.Encoding.Json.JsonEncoder _verbose =
            new(JsonEncodingMode.Verbose);
    }

    /// <summary>
    /// Wraps the native UADP encoder so the configured content masks and header
    /// members reach the message, exactly as the JSON encoder does. Without it
    /// the UADP path has the defect the JSON path had: the native writer group
    /// builds a message carrying none of them.
    /// </summary>
    internal sealed class ShadowUadpEncoder : INetworkMessageEncoder
    {
        public ShadowUadpEncoder(PubSubShadowEncodingRegistry encodings)
        {
            _encodings = encodings ?? throw new ArgumentNullException(nameof(encodings));
        }

        public string TransportProfileUri => _inner.TransportProfileUri;

        public int EstimatedHeaderOverhead => _inner.EstimatedHeaderOverhead;

        public ValueTask<ReadOnlyMemory<byte>> EncodeAsync(PubSubNetworkMessage networkMessage,
            PubSubNetworkMessageContext context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(networkMessage);
            if (networkMessage.CarriesNothing())
            {
                return new ValueTask<ReadOnlyMemory<byte>>(ReadOnlyMemory<byte>.Empty);
            }
            var marker = _encodings.ActiveGeneration.ResolveForWriterGroup(
                networkMessage.WriterGroupId);
            return _inner.EncodeAsync(ApplyProfile(networkMessage, marker.Profile),
                context, cancellationToken);
        }

        private static PubSubNetworkMessage ApplyProfile(
            PubSubNetworkMessage networkMessage, PubSubShadowMessageProfile? profile)
        {
            if (profile is null ||
                networkMessage is not Opc.Ua.PubSub.Encoding.Uadp.UadpNetworkMessage uadp)
            {
                return networkMessage;
            }
            var dataSetMessages = uadp.DataSetMessages;
            if (dataSetMessages.Count != 0)
            {
                var stamped = new List<PubSubDataSetMessage>(dataSetMessages.Count);
                foreach (var dataSetMessage in dataSetMessages)
                {
                    stamped.Add(dataSetMessage is
                        Opc.Ua.PubSub.Encoding.Uadp.UadpDataSetMessage jsonDataSet &&
                        profile.Writers.TryGetValue(jsonDataSet.DataSetWriterId, out var writer)
                        ? jsonDataSet with
                        {
                            ContentMask = (UadpDataSetMessageContentMask)
                                writer.DataSetMessageContentMask
                        }
                        : dataSetMessage);
                }
                uadp = uadp with { DataSetMessages = stamped };
            }
            return uadp with
            {
                ContentMask = (UadpNetworkMessageContentMask)profile.NetworkMessageContentMask,
                DataSetClassId = profile.DataSetClassId
            };
        }

        private readonly PubSubShadowEncodingRegistry _encodings;
        private readonly Opc.Ua.PubSub.Encoding.Uadp.UadpEncoder _inner = new();
    }

    internal sealed class NoEgressPubSubTransportFactory : IPubSubTransportFactory
    {
        public NoEgressPubSubTransportFactory(string transportProfileUri,
            PubSubShadowEncoding encoding, IPubSubShadowCaptureSink captureSink,
            PubSubShadowRuntimeStateProvider state,
            PubSubShadowEncodingRegistry? encodingRegistry = null)
        {
            TransportProfileUri = transportProfileUri ??
                throw new ArgumentNullException(nameof(transportProfileUri));
            _encoding = encoding;
            _captureSink = captureSink ?? throw new ArgumentNullException(nameof(captureSink));
            _state = state ?? throw new ArgumentNullException(nameof(state));
            _encodingRegistry = encodingRegistry;
        }

        public string TransportProfileUri { get; }

        public IPubSubTransport Create(PubSubConnectionDataType connection,
            ITelemetryContext telemetry, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(telemetry);
            ArgumentNullException.ThrowIfNull(timeProvider);
            var direction = PubSubTransportDirection.None;
            if (!connection.WriterGroups.IsNull && connection.WriterGroups.Count > 0)
            {
                direction |= PubSubTransportDirection.Send;
            }
            if (!connection.ReaderGroups.IsNull && connection.ReaderGroups.Count > 0)
            {
                direction |= PubSubTransportDirection.Receive;
            }
            var marker = _encodingRegistry?.ActiveGeneration.ResolveForConnection(connection)
                ?? new PubSubShadowEncodingMarker(null, _encoding);
            return new NoEgressPubSubTransport(TransportProfileUri, marker, direction,
                _captureSink, _state, timeProvider);
        }

        private readonly PubSubShadowEncoding _encoding;
        private readonly IPubSubShadowCaptureSink _captureSink;
        private readonly PubSubShadowRuntimeStateProvider _state;
        private readonly PubSubShadowEncodingRegistry? _encodingRegistry;
    }

    internal sealed class NoEgressPubSubTransport : IPubSubTransport
    {
        public NoEgressPubSubTransport(string transportProfileUri,
            PubSubShadowEncodingMarker marker, PubSubTransportDirection direction,
            IPubSubShadowCaptureSink captureSink, PubSubShadowRuntimeStateProvider state,
            TimeProvider timeProvider)
        {
            TransportProfileUri = transportProfileUri;
            _marker = marker ?? throw new ArgumentNullException(nameof(marker));
            Direction = direction;
            _captureSink = captureSink;
            _state = state;
            _timeProvider = timeProvider;
        }

        public string TransportProfileUri { get; }

        public PubSubTransportDirection Direction { get; }

        public bool IsConnected => _isConnected;

        public event EventHandler<PubSubTransportStateChangedEventArgs>? StateChanged;

        public ValueTask OpenAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _isConnected = true;
            StateChanged?.Invoke(this, new PubSubTransportStateChangedEventArgs(
                true, StatusCodes.Good, "No-egress shadow capture transport opened."));
            return default;
        }

        public ValueTask CloseAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _isConnected = false;
            StateChanged?.Invoke(this, new PubSubTransportStateChangedEventArgs(
                false, StatusCodes.Good, "No-egress shadow capture transport closed."));
            return default;
        }

        public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, string? topic = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _captureSink.CaptureAsync(new PubSubShadowCapture(_marker.Encoding,
                _timeProvider.GetUtcNow(), TransportProfileUri,
                CompressIfRequired(payload, _marker.Encoding).Span),
                cancellationToken).ConfigureAwait(false);
            _state.Captured();
        }

        public async IAsyncEnumerable<PubSubTransportFrame> ReceiveAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            yield break;
        }

        public async ValueTask DisposeAsync()
        {
            await CloseAsync().ConfigureAwait(false);
        }

        private static ReadOnlyMemory<byte> CompressIfRequired(ReadOnlyMemory<byte> payload,
            PubSubShadowEncoding encoding)
        {
            if (encoding is not (PubSubShadowEncoding.JsonGzip
                or PubSubShadowEncoding.JsonReversibleGzip))
            {
                return payload;
            }
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, true))
            {
                gzip.Write(payload.Span);
            }
            return output.ToArray();
        }

        private readonly PubSubShadowEncodingMarker _marker;
        private readonly IPubSubShadowCaptureSink _captureSink;
        private readonly PubSubShadowRuntimeStateProvider _state;
        private readonly TimeProvider _timeProvider;
        private bool _isConnected;
    }
}
