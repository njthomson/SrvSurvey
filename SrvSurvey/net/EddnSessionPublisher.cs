using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SrvSurvey.game;

namespace SrvSurvey.net
{
    // EDDN contract: https://github.com/EDCD/EDDN/blob/live/docs/Developers.md
    // Event selection and signal batching follow the proven EDMC integration:
    // https://github.com/EDCD/EDMarketConnector/blob/main/plugins/eddn.py
    /// <summary>
    /// Publishes one immutable Commander session. This object is owned and
    /// disposed by the corresponding Game instance.
    /// </summary>
    internal sealed class EddnSessionPublisher : IDisposable
    {
        private static readonly HashSet<string> journalEvents = new(StringComparer.Ordinal)
        {
            "CodexEntry",
            "ScanOrganic",
            "ApproachSettlement",
            "DockingGranted",
            "DockingDenied",
            "FSSAllBodiesFound",
            "FSSBodySignals",
            "FSSDiscoveryScan",
            "NavBeaconScan",
            "ScanBaryCentre",
            "Docked",
            "FSDJump",
            "CarrierJump",
            "Scan",
            "Location",
            "SAASignalsFound",
        };

        private readonly Lock sync = new();
        private readonly Lock enqueueSync = new();
        private readonly Lock companionSync = new();
        private readonly IEddnSessionSink sink;
        private readonly string commanderName;
        private readonly UploadPayloadHeader header;
        private readonly bool isLegacyClient;
        private readonly string journalFolder;
        private readonly Action<string> log;
        private readonly Func<string, JObject, CancellationToken, Task<EddnCompanionReadResult>> companionReader;
        private readonly CancellationTokenSource disposal = new();
        private CancellationTokenSource companionActivity = new();
        private readonly HashSet<Task> companionTasks = [];
        private readonly List<JObject> pendingSignals = [];
        private readonly Dictionary<string, (string value, DateTimeOffset? timestamp)> stationSignatures = new(StringComparer.Ordinal);
        private EddnSignalBatchContext? pendingSignalContext;
        private EddnLocationContext? location;
        private DateTimeOffset? systemEnteredAt;
        private bool? horizons;
        private bool? odyssey;
        private string? trackedBodyName;
        private int? trackedBodyId;
        private string? trackedBodyType;
        private bool isCrewMember;
        private volatile bool accepting = true;
        private volatile bool disposed;
        private int disposeStarted;

        internal EddnSessionPublisher(
            IEddnSessionSink sink,
            UploadPayloadHeader header,
            string journalFolder,
            EddnLocationContext? initialLocation,
            bool? initialHorizons = null,
            bool? initialOdyssey = null,
            string? initialBodyName = null,
            int? initialBodyId = null,
            string? initialBodyType = null,
            Action<string>? log = null,
            Func<string, JObject, CancellationToken, Task<EddnCompanionReadResult>>? companionReader = null)
        {
            ArgumentNullException.ThrowIfNull(sink);
            ArgumentNullException.ThrowIfNull(header);
            ArgumentException.ThrowIfNullOrWhiteSpace(journalFolder);
            if (string.IsNullOrWhiteSpace(header.uploaderID))
                throw new ArgumentException("An EDDN session requires a Commander name.", nameof(header));

            this.sink = sink;
            commanderName = header.uploaderID.Trim();
            this.header = header.clone();
            this.header.uploaderID = EddnTransport.createUploaderId(commanderName);
            isLegacyClient = EddnTransport.isLegacyGameClient(this.header.gameversion);
            this.journalFolder = journalFolder;
            location = initialLocation;
            horizons = initialHorizons;
            odyssey = initialOdyssey;
            if (!string.IsNullOrWhiteSpace(initialBodyName))
            {
                trackedBodyName = initialBodyName;
                trackedBodyId = initialBodyId;
                trackedBodyType = initialBodyType;
            }

            this.log = log ?? (message => Game.log(message));
            this.companionReader = companionReader
                ?? ((folder, journalEvent, cancellationToken) =>
                    EddnCompanionFileReader.read(
                        folder,
                        journalEvent,
                        cancellationToken));

            if (EddnTransport.isBetaOrAlphaGameClient(this.header.gameversion, this.header.gamebuild))
            {
                accepting = false;
                writeLog(
                    $"EDDN sharing is suppressed for beta/alpha Elite client ({this.header.gameversion} {this.header.gamebuild.Trim()}).");
            }
        }

        internal string commander => commanderName;

        internal void onJournalEntry(JObject raw, EddnStatusSnapshot? status = null)
        {
            ArgumentNullException.ThrowIfNull(raw);

            var eventName = raw.Value<string>("event");
            if (string.IsNullOrWhiteSpace(eventName)) return;

            if (eventName is "Fileheader" or "LoadGame")
            {
                var eventVersion = raw.Value<string>("gameversion");
                var eventBuild = raw.Value<string>("build");
                if (EddnTransport.isBetaOrAlphaGameClient(
                        eventVersion ?? header.gameversion,
                        eventBuild ?? header.gamebuild))
                {
                    stopSession(
                        $"EDDN stopped session '{commanderName}' after {eventName} reported a beta/alpha Elite client.");
                    return;
                }
            }

            if (eventName == "LoadGame")
            {
                var eventCommander = raw.Value<string>("Commander")?.Trim();
                if (!string.IsNullOrWhiteSpace(eventCommander)
                    && !eventCommander.Equals(commanderName, StringComparison.OrdinalIgnoreCase))
                {
                    stopSession(
                        $"EDDN stopped session '{commanderName}' after LoadGame identified Commander '{eventCommander}'; "
                        + "a new Game session must capture the new Commander before uploads resume.");
                    return;
                }
            }

            SignalBatch? batch = null;
            EddnMessageContext context;
            bool suppressForCrew;
            CancellationToken sessionToken;
            lock (sync)
            {
                if (disposed || !accepting) return;

                var eventTimestamp = EddnMessageSanitizer.getEventTimestamp(raw);
                var eventLocation = EddnMessageSanitizer.getLocation(raw);
                if (eventName != "FSSSignalDiscovered" && pendingSignals.Count > 0)
                    batch = takeOrResolveSignalBatchLocked(eventLocation);

                if (eventLocation != null)
                {
                    if (location?.systemAddress != eventLocation.systemAddress
                        || location.systemName != eventLocation.systemName)
                    {
                        systemEnteredAt = eventTimestamp;
                    }

                    location = eventLocation;
                    clearTrackedBodyLocked();
                }

                updateBodyContextLocked(raw);
                updateExpansionFlagsLocked(raw);

                if (eventName == "JoinACrew") isCrewMember = true;
                if (eventName is "QuitACrew" or "LoadGame") isCrewMember = false;
                suppressForCrew = isCrewMember;

                var statusBodyName = isStatusBodyCurrentLocked(status, eventTimestamp)
                    ? status?.bodyName
                    : null;
                context = new EddnMessageContext(
                    location,
                    horizons,
                    odyssey,
                    statusBodyName,
                    trackedBodyName,
                    trackedBodyId,
                    trackedBodyType,
                    status,
                    isLegacyClient);
                sessionToken = disposal.Token;
            }

            if (batch != null) publishSignalBatch(batch, sessionToken);

            if (eventName == "FSSSignalDiscovered")
            {
                collectSignal(raw, context, suppressForCrew, sessionToken);
                return;
            }

            if (suppressForCrew) return;
            if (eventName == "ScanOrganic" && raw.Value<string>("ScanType") == "Analyse") return;
            if (!journalEvents.Contains(eventName)
                && !EddnMessageSanitizer.isCompanionEvent(eventName))
            {
                return;
            }

            if (!sink.tryBeginIngestion(out var generation)) return;

            if (EddnMessageSanitizer.isCompanionEvent(eventName))
            {
                startCompanionRead(new JObject(raw), context, generation);
                return;
            }

            if (eventName is "CodexEntry" or "ScanOrganic"
                && status != null
                && !sink.verifyRuntimeAttribution(generation))
            {
                return;
            }

            if (EddnMessageSanitizer.tryBuildJournal(
                raw,
                context,
                out var prepared,
                out var reason))
            {
                if (!tryEnqueue(prepared!, generation, sessionToken)
                    && sink.isGenerationCurrent(generation))
                {
                    writeLog($"EDDN could not queue {prepared!.eventName} for upload.");
                }
            }
            else
            {
                writeLog($"EDDN skipped {eventName}: {reason}");
            }
        }

        internal Task waitForCompanionReadsAsync()
        {
            Task[] active;
            lock (companionSync)
                active = companionTasks.ToArray();
            return active.Length == 0 ? Task.CompletedTask : Task.WhenAll(active);
        }

        private void startCompanionRead(
            JObject journalEvent,
            EddnMessageContext context,
            long generation)
        {
            lock (companionSync)
            {
                if (disposed || !accepting) return;
                var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    disposal.Token,
                    companionActivity.Token);
                // Dispatch off the journal callback thread so even File.Exists / FileStream open never block UI.
                var task = Task.Run(
                    () => processCompanionFile(journalEvent, context, generation, linked),
                    CancellationToken.None);
                if (!task.IsCompleted)
                {
                    companionTasks.Add(task);
                    _ = task.ContinueWith(
                        completed => completeCompanionTask(completed),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }

        private void completeCompanionTask(Task completed)
        {
            lock (companionSync)
                companionTasks.Remove(completed);

            if (completed.IsFaulted)
                writeLog($"EDDN companion task failed: {completed.Exception?.GetBaseException().Message}");
        }

        private void collectSignal(
            JObject raw,
            EddnMessageContext context,
            bool suppressForCrew,
            CancellationToken sessionToken)
        {
            if (suppressForCrew || !sink.tryBeginIngestion(out var generation))
            {
                clearSignals();
                return;
            }

            var signalAddress = raw.Value<long?>("SystemAddress");
            if (signalAddress is not > 0) return;

            SignalBatch? previousBatch = null;
            lock (sync)
            {
                if (disposed || !accepting) return;

                if (pendingSignalContext != null
                    && (pendingSignalContext.generation != generation
                        || pendingSignalContext.systemAddress != signalAddress.Value))
                {
                    if (pendingSignalContext.location != null)
                        previousBatch = takeSignalBatchLocked();
                    else
                        clearSignalsLocked();
                }

                if (pendingSignalContext == null)
                {
                    var matchingLocation = location?.systemAddress == signalAddress.Value
                        ? location
                        : null;
                    pendingSignalContext = new EddnSignalBatchContext(
                        signalAddress.Value,
                        matchingLocation,
                        context.horizons,
                        context.odyssey,
                        generation);
                }

                pendingSignals.Add(new JObject(raw));
            }

            if (previousBatch != null)
                publishSignalBatch(previousBatch, sessionToken);
        }

        private void publishSignalBatch(
            SignalBatch batch,
            CancellationToken cancellationToken,
            bool allowDisposedBatch = false)
        {
            if (!EddnMessageSanitizer.tryBuildSignalBatch(
                batch.signals,
                batch.context.location,
                batch.context.isHorizons,
                batch.context.isOdyssey,
                out var prepared,
                out var reason,
                isLegacyClient))
            {
                if (reason != "no public signals remained after filtering")
                    writeLog($"EDDN skipped FSSSignalDiscovered batch: {reason}");
                return;
            }

            if (!tryEnqueue(
                prepared!,
                batch.context.generation,
                cancellationToken,
                allowDisposedBatch: allowDisposedBatch)
                && sink.isGenerationCurrent(batch.context.generation))
            {
                writeLog("EDDN could not queue FSSSignalDiscovered for upload.");
            }
        }

        private async Task processCompanionFile(
            JObject journalEvent,
            EddnMessageContext context,
            long generation,
            CancellationTokenSource linked)
        {
            var eventName = journalEvent.Value<string>("event") ?? "companion file";
            var cancellationToken = linked.Token;
            try
            {
                if (!sink.verifyRuntimeAttribution(generation))
                    return;

                var read = await companionReader(
                    journalFolder,
                    journalEvent,
                    cancellationToken).ConfigureAwait(false);
                if (!read.isSuccess)
                {
                    if (!cancellationToken.IsCancellationRequested)
                        writeLog($"EDDN skipped {eventName}: {read.error}");
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!sink.verifyRuntimeAttribution(generation))
                    return;

                if (!EddnMessageSanitizer.tryBuildCompanion(
                    read.content!,
                    context,
                    out var prepared,
                    out var reason))
                {
                    writeLog($"EDDN skipped {eventName}: {reason}");
                    return;
                }

                var signature = getCompanionSignature(prepared!);
                if (!reserveSignature(signature)) return;

                var queued = tryEnqueue(
                    prepared!,
                    generation,
                    cancellationToken,
                    onRejected: () => releaseSignature(signature));
                if (!queued) releaseSignature(signature);
                if (!queued && !cancellationToken.IsCancellationRequested && sink.isGenerationCurrent(generation))
                    writeLog($"EDDN could not queue {eventName} for upload.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The owning Game ended or paused; stale companion data must not cross sessions.
            }
            catch (Exception ex) when (
                ex is IOException
                    or JsonException
                    or UnauthorizedAccessException
                    or InvalidDataException)
            {
                if (!cancellationToken.IsCancellationRequested)
                    writeLog($"EDDN skipped {eventName}: {ex.Message}");
            }
            finally
            {
                linked.Dispose();
            }
        }

        private void updateExpansionFlagsLocked(JObject raw)
        {
            var eventName = raw.Value<string>("event");
            if (eventName == "Fileheader")
            {
                horizons = null;
                odyssey = null;
                return;
            }

            if (eventName != "LoadGame") return;

            horizons = raw.Value<bool?>("Horizons");
            odyssey = raw.Value<bool?>("Odyssey");
        }

        private void updateBodyContextLocked(JObject raw)
        {
            var eventName = raw.Value<string>("event");
            if (eventName is "FSDJump" or "CarrierJump" or "StartJump" or "LeaveBody")
            {
                clearTrackedBodyLocked();
                return;
            }

            if (eventName is "ApproachBody" or "SupercruiseExit" or "Location")
            {
                var bodyName = raw.Value<string>("BodyName") ?? raw.Value<string>("Body");
                var bodyId = raw.Value<int?>("BodyID");
                if (!string.IsNullOrWhiteSpace(bodyName) && bodyId is >= 0)
                {
                    trackedBodyName = bodyName;
                    trackedBodyId = bodyId;
                    trackedBodyType = raw.Value<string>("BodyType") ?? "Planet";
                }
            }
        }

        private void clearTrackedBodyLocked()
        {
            trackedBodyName = null;
            trackedBodyId = null;
            trackedBodyType = null;
        }

        private bool isStatusBodyCurrentLocked(
            EddnStatusSnapshot? status,
            DateTimeOffset? eventTimestamp)
        {
            if (status == null || string.IsNullOrWhiteSpace(status.bodyName)) return false;

            if (!string.IsNullOrWhiteSpace(trackedBodyName)
                && string.Equals(trackedBodyName, status.bodyName, StringComparison.Ordinal))
            {
                return true;
            }

            return eventTimestamp.HasValue
                && status.timestamp == eventTimestamp
                && (!systemEnteredAt.HasValue || status.timestamp > systemEnteredAt);
        }

        private static (string key, string value, DateTimeOffset? timestamp, bool isTimelyStation) getCompanionSignature(
            EddnPreparedMessage prepared)
        {
            var timestamp = EddnMessageSanitizer.getEventTimestamp(prepared.message);
            var comparable = new JObject(prepared.message);
            comparable.Remove("timestamp");
            var key = prepared.eventName == "NavRoute"
                ? prepared.schemaRef
                : prepared.schemaRef + ":" + getMarketSignatureKey(prepared.message);
            return (
                key,
                comparable.ToString(Formatting.None),
                timestamp,
                EddnTransport.isTimelyStationSchema(prepared.schemaRef));
        }

        private static string getMarketSignatureKey(JObject message)
        {
            var marketId = EddnMessageSanitizer.readMarketId(message);
            return marketId.status == MarketIdStatus.Valid
                ? marketId.value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "0";
        }

        private bool reserveSignature((string key, string value, DateTimeOffset? timestamp, bool isTimelyStation) signature)
        {
            lock (sync)
            {
                if (disposed || !accepting) return false;
                if (stationSignatures.TryGetValue(signature.key, out var existing)
                    && existing.value == signature.value
                    && !isTimelySignatureExpired(existing.timestamp, signature.timestamp, signature.isTimelyStation))
                {
                    return false;
                }

                stationSignatures[signature.key] = (signature.value, signature.timestamp);
                return true;
            }
        }

        private void releaseSignature((string key, string value, DateTimeOffset? timestamp, bool isTimelyStation) signature)
        {
            lock (sync)
            {
                if (stationSignatures.TryGetValue(signature.key, out var existing)
                    && existing.value == signature.value
                    && existing.timestamp == signature.timestamp)
                {
                    stationSignatures.Remove(signature.key);
                }
            }
        }

        private static bool isTimelySignatureExpired(
            DateTimeOffset? existingTimestamp,
            DateTimeOffset? nextTimestamp,
            bool isTimelyStation)
        {
            return isTimelyStation
                && existingTimestamp.HasValue
                && nextTimestamp.HasValue
                && nextTimestamp.Value - existingTimestamp.Value >= EddnTransport.TimelyStationMaxAge;
        }

        private bool tryEnqueue(
            EddnPreparedMessage prepared,
            long generation,
            CancellationToken cancellationToken,
            bool allowDisposedBatch = false,
            Action? onRejected = null)
        {
            lock (enqueueSync)
            {
                if (!allowDisposedBatch && cancellationToken.IsCancellationRequested)
                    return false;
                lock (sync)
                {
                    if (!allowDisposedBatch && (disposed || !accepting))
                        return false;
                }

                return sink.tryEnqueue(prepared, header, generation, onRejected);
            }
        }

        private SignalBatch? takeOrResolveSignalBatchLocked(EddnLocationContext? eventLocation)
        {
            if (pendingSignals.Count == 0 || pendingSignalContext == null) return null;

            // Signals already bound to a known system flush immediately with that origin context.
            if (pendingSignalContext.location != null)
                return takeSignalBatchLocked();

            // Unresolved destination signals written ahead of FSDJump wait for the arrival event.
            if (eventLocation == null) return null;

            if (pendingSignalContext.systemAddress == eventLocation.systemAddress)
            {
                pendingSignalContext = pendingSignalContext with { location = eventLocation };
                return takeSignalBatchLocked();
            }

            // A different system arrived; discard the unmatched unresolved signals.
            clearSignalsLocked();
            return null;
        }

        private SignalBatch? takeSignalBatchLocked()
        {
            if (pendingSignals.Count == 0 || pendingSignalContext == null) return null;
            var batch = new SignalBatch(
                pendingSignals.Select(signal => new JObject(signal)).ToArray(),
                pendingSignalContext);
            clearSignalsLocked();
            return batch;
        }

        private void clearSignals()
        {
            lock (sync) clearSignalsLocked();
        }

        private void clearSignalsLocked()
        {
            pendingSignals.Clear();
            pendingSignalContext = null;
        }

        private void stopSession(string logMessage)
        {
            CancellationTokenSource? previousActivity;
            lock (enqueueSync)
            {
                lock (sync)
                {
                    if (disposed || !accepting) return;
                    accepting = false;
                    clearSignalsLocked();
                    stationSignatures.Clear();
                }

                lock (companionSync)
                {
                    previousActivity = companionActivity;
                    companionActivity = new CancellationTokenSource();
                }
            }

            try
            {
                disposal.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Dispose won the race while stopping the session.
            }

            cancelAndDispose(previousActivity);
            writeLog(logMessage);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposeStarted, 1) != 0) return;

            SignalBatch? batch;
            CancellationTokenSource activityToCancel;
            lock (enqueueSync)
            {
                lock (sync)
                {
                    disposed = true;
                    accepting = false;
                    batch = pendingSignalContext?.location != null
                        ? takeSignalBatchLocked()
                        : null;
                    clearSignalsLocked();
                    stationSignatures.Clear();
                }

                lock (companionSync)
                {
                    activityToCancel = companionActivity;
                }
            }

            disposal.Cancel();
            activityToCancel.Cancel();

            if (batch != null)
                publishSignalBatch(batch, CancellationToken.None, allowDisposedBatch: true);

            Task? activeReads;
            lock (companionSync)
                activeReads = companionTasks.Count > 0 ? Task.WhenAll(companionTasks) : null;

            if (activeReads is { IsCompleted: false })
            {
                _ = activeReads.ContinueWith(
                    _ =>
                    {
                        activityToCancel.Dispose();
                        disposal.Dispose();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                activityToCancel.Dispose();
                disposal.Dispose();
            }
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
                // Diagnostics must never interrupt journal handling.
            }
        }

        private static void cancelAndDispose(CancellationTokenSource? cancellation)
        {
            if (cancellation is null) return;
            try
            {
                cancellation.Cancel();
            }
            finally
            {
                cancellation.Dispose();
            }
        }

        private sealed record EddnSignalBatchContext(
            long systemAddress,
            EddnLocationContext? location,
            bool? isHorizons,
            bool? isOdyssey,
            long generation);

        private sealed record SignalBatch(
            IReadOnlyList<JObject> signals,
            EddnSignalBatchContext context);
    }
}
