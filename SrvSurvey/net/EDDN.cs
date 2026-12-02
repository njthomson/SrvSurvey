using SrvSurvey.game;
using System.Threading.Channels;

namespace SrvSurvey.net
{
    /// <summary>
    /// Application-lifetime EDDN delivery service. Commander and journal state
    /// belong to <see cref="EddnSessionPublisher"/>, while this service owns the
    /// durable outbox, its background persistence writer, and runtime safety checks.
    /// </summary>
    internal sealed class EDDN : IEddnSessionSink, IDisposable
    {
        private const int maximumStagedWrites = 4096;
        private static readonly TimeSpan disposeDrainTimeout = TimeSpan.FromSeconds(5);

        private readonly Lock sync = new();
        private readonly EddnTransport transport;
        private readonly EddnOutbox outbox;
        private readonly Func<bool> hasMultipleEliteProcesses;
        private readonly Action<string> log;
        private readonly Channel<OutboxCommand> commands;
        private readonly Task writerTask;
        private bool sharingEnabled;
        private bool publishingSuspended;
        private bool processDetectionWarningReported;
        private bool disposed;
        private long ingestionGeneration;
        private long consentGeneration;
        private int stagedWriteCount;

        internal EDDN()
        {
            transport = new EddnTransport(userAgent: Program.userAgent);
            outbox = new EddnOutbox(
                Path.Combine(Program.dataFolder, "eddn-outbox-v1.json"),
                transport,
                runtimeUploadAllowed: isRuntimeUploadAllowed);
            hasMultipleEliteProcesses = Elite.refreshManyGameProcs;
            log = message => Game.log(message);
            sharingEnabled = Game.settings.eddnUploadEnabled;
            commands = createCommandChannel();
            writerTask = Task.Run(runOutboxWriterAsync);
            commands.Writer.TryWrite(new SetEnabledCommand(sharingEnabled));
        }

        internal EDDN(
            EddnTransport transport,
            EddnOutbox outbox,
            bool initialEnabled,
            Func<bool>? hasMultipleEliteProcesses = null,
            Action<string>? log = null)
        {
            ArgumentNullException.ThrowIfNull(transport);
            ArgumentNullException.ThrowIfNull(outbox);
            this.transport = transport;
            this.outbox = outbox;
            this.hasMultipleEliteProcesses = hasMultipleEliteProcesses ?? (() => false);
            this.log = log ?? (message => Game.log(message));
            sharingEnabled = initialEnabled;
            commands = createCommandChannel();
            writerTask = Task.Run(runOutboxWriterAsync);
            commands.Writer.TryWrite(new SetEnabledCommand(sharingEnabled));
        }

        internal int pendingCount => outbox.pendingCount + Math.Max(0, Volatile.Read(ref stagedWriteCount));

        internal void setEnabled(bool enabled)
        {
            lock (sync)
            {
                if (disposed) return;
                if (!enabled || sharingEnabled != enabled)
                {
                    ingestionGeneration++;
                    consentGeneration++;
                }

                sharingEnabled = enabled;
                commands.Writer.TryWrite(new SetEnabledCommand(enabled));
            }
        }

        internal void refreshRuntimeSafety()
        {
            lock (sync)
            {
                if (disposed || !sharingEnabled) return;
            }

            try
            {
                refreshGameProcessSafety(hasMultipleEliteProcesses());
            }
            catch (Exception ex)
            {
                onProcessCheckFailed(ex);
            }
        }

        internal void refreshRuntimeSafety(bool hasMultipleEliteProcesses)
        {
            lock (sync)
            {
                if (disposed || !sharingEnabled) return;
            }

            refreshGameProcessSafety(hasMultipleEliteProcesses);
        }

        internal void onProcessCheckFailed(Exception? ex = null)
        {
            bool shouldLog;
            lock (sync)
            {
                if (disposed || !sharingEnabled) return;
                shouldLog = !processDetectionWarningReported;
                processDetectionWarningReported = true;
            }

            var changed = setSuspended(
                true,
                "EDDN sharing is paused because running Elite instances could not be checked; pending uploads were preserved.");
            if (shouldLog && !changed && ex != null)
                writeLog($"EDDN sharing is paused because running Elite instances could not be checked: {ex.Message}");
        }

        internal bool setSuspended(bool suspended, string? pauseMessage = null)
        {
            lock (sync)
            {
                if (disposed || publishingSuspended == suspended) return false;
                publishingSuspended = suspended;
                ingestionGeneration++;
                commands.Writer.TryWrite(new SetSuspendedCommand(suspended));
            }

            writeLog(suspended
                ? pauseMessage
                    ?? "EDDN sharing is paused while multiple Elite instances are active; pending uploads were preserved."
                : "EDDN sharing resumed after runtime attribution checks passed.");
            return true;
        }

        internal Task flushWritesAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (sync)
            {
                if (disposed)
                {
                    tcs.TrySetResult();
                    return tcs.Task;
                }

                if (!commands.Writer.TryWrite(new FlushCommand(tcs)))
                    tcs.TrySetResult();
            }

            return tcs.Task;
        }

        bool IEddnSessionSink.tryBeginIngestion(out long generation)
        {
            lock (sync)
            {
                generation = ingestionGeneration;
                return !disposed && !publishingSuspended && sharingEnabled;
            }
        }

        bool IEddnSessionSink.isGenerationCurrent(long generation)
        {
            lock (sync)
            {
                return !disposed
                    && !publishingSuspended
                    && sharingEnabled
                    && ingestionGeneration == generation;
            }
        }

        bool IEddnSessionSink.verifyRuntimeAttribution(long expectedGeneration)
        {
            refreshRuntimeSafety();
            lock (sync)
            {
                return !disposed
                    && !publishingSuspended
                    && sharingEnabled
                    && ingestionGeneration == expectedGeneration;
            }
        }

        bool IEddnSessionSink.tryEnqueue(
            EddnPreparedMessage prepared,
            UploadPayloadHeader header,
            long expectedGeneration,
            Action? onRejected)
        {
            ArgumentNullException.ThrowIfNull(prepared);
            ArgumentNullException.ThrowIfNull(header);

            long acceptedConsentGeneration;
            var queued = EddnTransport.prepare(
                prepared.message,
                prepared.schemaRef,
                header);

            lock (sync)
            {
                if (disposed
                    || publishingSuspended
                    || !sharingEnabled
                    || ingestionGeneration != expectedGeneration
                    || Volatile.Read(ref stagedWriteCount) >= maximumStagedWrites)
                {
                    return false;
                }

                acceptedConsentGeneration = consentGeneration;
                Interlocked.Increment(ref stagedWriteCount);
                if (!commands.Writer.TryWrite(new PersistCommand(
                    queued,
                    acceptedConsentGeneration,
                    prepared.eventName,
                    onRejected)))
                {
                    Interlocked.Decrement(ref stagedWriteCount);
                    return false;
                }

                return true;
            }
        }

        private void refreshGameProcessSafety(bool hasMultipleEliteProcesses)
        {
            lock (sync) processDetectionWarningReported = false;
            setSuspended(hasMultipleEliteProcesses);
        }

        private bool isRuntimeUploadAllowed()
        {
            lock (sync)
            {
                if (disposed || publishingSuspended || !sharingEnabled)
                    return false;
            }

            try
            {
                return !hasMultipleEliteProcesses();
            }
            catch
            {
                return false;
            }
        }

        private async Task runOutboxWriterAsync()
        {
            await foreach (var command in commands.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    switch (command)
                    {
                        case PersistCommand persist:
                            handlePersist(persist);
                            break;

                        case SetEnabledCommand setEnabledCmd:
                            handleSetEnabled(setEnabledCmd.enabled);
                            break;

                        case SetSuspendedCommand setSuspendedCmd:
                            outbox.setSuspended(setSuspendedCmd.suspended);
                            break;

                        case FlushCommand flush:
                            flush.completion.TrySetResult();
                            break;
                    }
                }
                catch (Exception ex)
                {
                    if (command is FlushCommand flush)
                        flush.completion.TrySetResult();
                    writeLog($"EDDN background queue command failed: {ex.Message}");
                }
            }
        }

        private void handlePersist(PersistCommand persist)
        {
            var persisted = false;
            try
            {
                bool consentCurrent;
                lock (sync)
                {
                    consentCurrent = sharingEnabled
                        && consentGeneration == persist.expectedConsentGeneration;
                }

                if (consentCurrent)
                    persisted = outbox.enqueue(persist.message, allowWhileSuspended: true);
            }
            finally
            {
                Interlocked.Decrement(ref stagedWriteCount);
            }

            if (!persisted)
            {
                persist.onRejected?.Invoke();
                bool consentStillCurrent;
                lock (sync)
                {
                    consentStillCurrent = !disposed
                        && sharingEnabled
                        && consentGeneration == persist.expectedConsentGeneration;
                }

                if (consentStillCurrent)
                    writeLog($"EDDN could not persist {persist.eventName} for upload.");
            }
        }

        private void handleSetEnabled(bool enabled)
        {
            if (enabled)
            {
                bool draining;
                bool isSuspended;
                lock (sync)
                {
                    if (!sharingEnabled) return;
                    draining = disposed;
                    isSuspended = publishingSuspended;
                }

                if (!draining)
                {
                    refreshRuntimeSafety();
                    lock (sync)
                    {
                        if (!sharingEnabled) return;
                        draining = disposed;
                        isSuspended = publishingSuspended;
                    }
                }

                outbox.setSuspended(isSuspended);
                outbox.setEnabled(
                    true,
                    discardPendingWhenDisabled: false,
                    startProcessing: !draining);
            }
            else
            {
                outbox.setEnabled(false, discardPendingWhenDisabled: true);
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                ingestionGeneration++;
                commands.Writer.TryComplete();
            }

            try
            {
                writerTask.Wait(disposeDrainTimeout);
            }
            catch
            {
                // Shutdown must remain non-throwing.
            }

            outbox.Dispose();
            transport.Dispose();
        }

        private void writeLog(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            try
            {
                log(message);
            }
            catch
            {
                // Diagnostics must never interrupt EDDN delivery.
            }
        }

        private static Channel<OutboxCommand> createCommandChannel() =>
            Channel.CreateUnbounded<OutboxCommand>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });

        private abstract record OutboxCommand;

        private sealed record PersistCommand(
            EddnQueuedMessage message,
            long expectedConsentGeneration,
            string eventName,
            Action? onRejected) : OutboxCommand;

        private sealed record SetEnabledCommand(bool enabled) : OutboxCommand;

        private sealed record SetSuspendedCommand(bool suspended) : OutboxCommand;

        private sealed record FlushCommand(TaskCompletionSource completion) : OutboxCommand;
    }

    /// <summary>Small boundary consumed by a single Game-owned EDDN session.</summary>
    internal interface IEddnSessionSink
    {
        bool tryBeginIngestion(out long generation);

        bool isGenerationCurrent(long generation);

        bool verifyRuntimeAttribution(long expectedGeneration);

        bool tryEnqueue(
            EddnPreparedMessage prepared,
            UploadPayloadHeader header,
            long expectedGeneration,
            Action? onRejected = null);
    }
}
