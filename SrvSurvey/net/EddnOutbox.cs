using Newtonsoft.Json;
using SrvSurvey.game;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SrvSurvey.net
{
    /// <summary>
    /// A durable, ordered EDDN replay queue modelled after EDMC's sender queue
    /// (https://github.com/EDCD/EDMarketConnector/blob/main/plugins/eddn.py).
    /// Messages are persisted before the first network attempt and transient
    /// failures wait at least one minute before another attempt.
    /// </summary>
    internal sealed class EddnOutbox : IDisposable
    {
        private static readonly TimeSpan startupDelay = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan sendSpacing = TimeSpan.FromMilliseconds(400);
        private static readonly TimeSpan minimumRetryDelay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan maximumRetryDelay = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan ownershipRetryDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan defaultSuccessLogInterval = TimeSpan.FromMinutes(15);
        private const int defaultMaximumPendingMessages = 4096;
        private const long defaultMaximumStoreBytes = 64L * 1024 * 1024;
        private const string purgeMarkerFilename = ".purged";

        private readonly string storeFolder;
        private readonly string purgeMarkerPath;
        private readonly string ownershipPath;
        private readonly EddnTransport transport;
        private readonly Action<string> log;
        private readonly Func<DateTimeOffset> utcNow;
        private readonly bool automaticProcessing;
        private readonly Func<bool> runtimeUploadAllowed;
        private readonly int maximumPendingMessages;
        private readonly long maximumStoreBytes;
        private readonly SuccessLogAggregator successLogs;
        private readonly Lock sync = new();
        private readonly Lock timerSync = new();
        private readonly SemaphoreSlim processing = new(1, 1);
        private readonly System.Threading.Timer timer;
        private readonly CancellationTokenSource shutdown = new();
        private CancellationTokenSource activityCancellation = new();
        private List<EddnQueuedMessage> pending = [];
        private readonly Dictionary<Guid, long> persistedBytes = [];
        private readonly HashSet<Guid> loadCycleIds = [];
        private long storeBytes;
        private long scheduleVersion;
        private int cachedPendingCount;
        private FileStream? ownershipLease;
        private bool enabled;
        private bool suspended;
        private bool wakeRequested;
        private bool loadingTruncated;
        private bool ownershipWarningReported;
        private volatile bool disposed;

        internal EddnOutbox(
            string filepath,
            EddnTransport transport,
            Func<bool>? runtimeUploadAllowed = null)
            : this(
                filepath,
                transport,
                log: null,
                utcNow: null,
                automaticProcessing: true,
                runtimeUploadAllowed: runtimeUploadAllowed)
        {
        }

        internal EddnOutbox(
            string filepath,
            EddnTransport transport,
            Action<string>? log = null,
            Func<DateTimeOffset>? utcNow = null,
            bool automaticProcessing = true,
            Func<bool>? runtimeUploadAllowed = null,
            int maximumPendingMessages = defaultMaximumPendingMessages,
            long maximumStoreBytes = defaultMaximumStoreBytes,
            TimeSpan? successLogInterval = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filepath);
            ArgumentNullException.ThrowIfNull(transport);
            if (maximumPendingMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumPendingMessages));
            if (maximumStoreBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumStoreBytes));

            storeFolder = filepath + ".d";
            purgeMarkerPath = Path.Combine(storeFolder, purgeMarkerFilename);
            ownershipPath = getOwnershipPath(filepath);
            this.transport = transport;
            this.log = log ?? (message => Game.log(message));
            this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
            this.automaticProcessing = automaticProcessing;
            this.runtimeUploadAllowed = runtimeUploadAllowed ?? (() => true);
            this.maximumPendingMessages = maximumPendingMessages;
            this.maximumStoreBytes = maximumStoreBytes;
            successLogs = new SuccessLogAggregator(
                this.utcNow,
                successLogInterval ?? defaultSuccessLogInterval);
            timer = new System.Threading.Timer(
                _ => triggerProcessing(),
                null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
        }

        internal int pendingCount => Volatile.Read(ref cachedPendingCount);

        internal bool hasExclusiveOwnership
        {
            get
            {
                lock (sync) return ownershipLease is not null;
            }
        }

        internal void setEnabled(
            bool value,
            bool discardPendingWhenDisabled,
            bool startProcessing = true)
        {
            string? persistenceLog = null;
            string? sharingLog = null;
            CancellationTokenSource? cancellation = null;
            List<string> ownershipLogs = [];
            TimeSpan? scheduleDelay = null;
            var shouldStopTimer = false;
            long version = 0;
            lock (sync)
            {
                if (disposed) return;

                var changed = enabled != value;
                var shouldAcquire = value
                    || (discardPendingWhenDisabled
                        && (enabled || ownershipLease is not null || Directory.Exists(storeFolder)));
                var acquiredOwnership = false;
                if (shouldAcquire)
                {
                    var hadOwnership = ownershipLease is not null;
                    tryAcquireOwnershipLocked(ownershipLogs);
                    acquiredOwnership = !hadOwnership && ownershipLease is not null;
                }

                enabled = value;
                if (!enabled)
                {
                    wakeRequested = false;
                    cancellation = replaceActivityCancellationLocked();
                    if (discardPendingWhenDisabled
                        && ownershipLease is not null
                        && (pending.Count > 0 || loadingTruncated || Directory.Exists(storeFolder)))
                    {
                        var count = pending.Count;
                        var includedUnloadedFiles = loadingTruncated;
                        clearPendingStateLocked();
                        persistenceLog = deleteStore(recordPurgeOnFailure: true);
                        if (count > 0 || includedUnloadedFiles)
                        {
                            sharingLog = includedUnloadedFiles
                                ? "EDDN discarded all pending uploads because sharing was disabled."
                                : $"EDDN discarded {count:N0} pending upload(s) because sharing was disabled.";
                        }
                    }

                    shouldStopTimer = true;
                    version = nextScheduleVersionLocked();
                }
                else if (suspended || !startProcessing)
                {
                    wakeRequested = false;
                    shouldStopTimer = true;
                    version = nextScheduleVersionLocked();
                }
                else if (ownershipLease is null)
                {
                    wakeRequested = true;
                    scheduleDelay = ownershipRetryDelay;
                    version = nextScheduleVersionLocked();
                }
                else if (changed || acquiredOwnership)
                {
                    wakeRequested = true;
                    scheduleDelay = startupDelay;
                    version = nextScheduleVersionLocked();
                }
            }

            cancelAndDispose(cancellation);
            if (shouldStopTimer)
                stopTimer(version);
            else if (scheduleDelay.HasValue)
                schedule(scheduleDelay.Value, version);

            if (!value) releaseOwnershipIfIdle();
            writeLogs(ownershipLogs);
            writeLog(persistenceLog);
            writeLog(sharingLog);
        }

        internal void setSuspended(bool value)
        {
            CancellationTokenSource? cancellation = null;
            List<string> ownershipLogs = [];
            TimeSpan? scheduleDelay = null;
            var shouldStopTimer = false;
            long version = 0;
            lock (sync)
            {
                if (disposed || suspended == value) return;
                suspended = value;
                if (suspended)
                {
                    wakeRequested = false;
                    cancellation = replaceActivityCancellationLocked();
                    shouldStopTimer = true;
                    version = nextScheduleVersionLocked();
                }
                else if (enabled)
                {
                    tryAcquireOwnershipLocked(ownershipLogs);
                    if (ownershipLease is null)
                    {
                        wakeRequested = true;
                        scheduleDelay = ownershipRetryDelay;
                        version = nextScheduleVersionLocked();
                    }
                    else if (pending.Count > 0)
                    {
                        wakeRequested = true;
                        scheduleDelay = TimeSpan.Zero;
                        version = nextScheduleVersionLocked();
                    }
                }
            }

            cancelAndDispose(cancellation);
            if (shouldStopTimer)
                stopTimer(version);
            else if (scheduleDelay.HasValue)
                schedule(scheduleDelay.Value, version);

            writeLogs(ownershipLogs);
        }

        internal bool enqueue(EddnQueuedMessage message, bool allowWhileSuspended = false)
        {
            ArgumentNullException.ThrowIfNull(message);
            string? persistenceLog = null;
            var queued = false;
            var shouldSchedule = false;
            long version = 0;
            lock (sync)
            {
                if (!enabled
                    || (!allowWhileSuspended && suspended)
                    || disposed
                    || ownershipLease is null)
                {
                    return false;
                }

                if (pending.Count >= maximumPendingMessages)
                {
                    persistenceLog =
                        $"EDDN did not queue {eventName(message)} because the local backlog reached {maximumPendingMessages:N0} messages.";
                }
                else
                {
                    pending.Add(message);
                    if (!persistMessage(message, out persistenceLog))
                    {
                        pending.Remove(message);
                    }
                    else
                    {
                        Volatile.Write(ref cachedPendingCount, pending.Count);
                        queued = true;
                        if (!suspended)
                        {
                            wakeRequested = true;
                            shouldSchedule = true;
                            version = nextScheduleVersionLocked();
                        }
                    }
                }
            }

            writeLog(persistenceLog);
            if (!queued) return false;

            if (shouldSchedule) schedule(TimeSpan.Zero, version);
            return true;
        }

        internal async Task processDue(CancellationToken cancellationToken = default)
        {
            if (!await processing.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
            var retrigger = false;
            try
            {
                if (!ensureOwnershipForProcessing()) return;

                while (true)
                {
                    if (!checkRuntimeUploadAllowed()) return;

                    if (!tryDequeueReadyMessage(
                        cancellationToken,
                        out var next,
                        out var combined,
                        out var nextDelay,
                        out var version))
                    {
                        if (nextDelay.HasValue)
                            schedule(nextDelay.Value, version);
                        else
                            stopTimer(version);
                        return;
                    }

                    using (combined)
                    {
                        EddnUploadResult? result = null;
                        Exception? failure = null;
                        try
                        {
                            result = await transport.upload(next!, combined!.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (
                            cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (OperationCanceledException) when (
                            shutdown.IsCancellationRequested || combined!.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                        {
                            failure = ex;
                        }

                        var continueLoop = applyUploadOutcome(
                            next!,
                            result,
                            failure,
                            out var outcomeDelay,
                            out var stopAfterOutcome,
                            out var outcomeVersion);
                        if (stopAfterOutcome)
                            stopTimer(outcomeVersion);
                        else if (outcomeDelay.HasValue)
                            schedule(outcomeDelay.Value, outcomeVersion);

                        if (!continueLoop) return;

                        try
                        {
                            await Task.Delay(sendSpacing, combined!.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (
                            !cancellationToken.IsCancellationRequested)
                        {
                            return;
                        }
                    }
                }
            }
            finally
            {
                releaseOwnershipIfInactive();
                lock (sync)
                {
                    retrigger = wakeRequested
                        && enabled
                        && !suspended
                        && !disposed
                        && automaticProcessing
                        && ownershipLease is not null;
                }

                processing.Release();
                if (retrigger) triggerProcessing();
            }
        }

        public void Dispose()
        {
            CancellationTokenSource? cancellation;
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                enabled = false;
                suspended = true;
                wakeRequested = false;
                cancellation = replaceActivityCancellationLocked();
            }

            cancelAndDispose(cancellation);
            shutdown.Cancel();
            lock (timerSync)
                timer.Dispose();

            if (processing.Wait(0))
            {
                try
                {
                    releaseOwnershipIfInactive();
                }
                finally
                {
                    processing.Release();
                }
            }

            var finalSummary = successLogs.flushSummary();
            writeLog(finalSummary);
        }

        private bool ensureOwnershipForProcessing()
        {
            List<string> ownershipLogs = [];
            var hasOwnership = false;
            var retryLater = false;
            long version = 0;
            lock (sync)
            {
                if (!enabled || suspended || disposed) return false;
                if (ownershipLease is null)
                    tryAcquireOwnershipLocked(ownershipLogs);

                hasOwnership = ownershipLease is not null;
                if (!hasOwnership)
                {
                    wakeRequested = false;
                    retryLater = true;
                    version = nextScheduleVersionLocked();
                }
            }

            writeLogs(ownershipLogs);
            if (retryLater) schedule(ownershipRetryDelay, version);
            return hasOwnership;
        }

        private bool checkRuntimeUploadAllowed()
        {
            bool mayUpload;
            try
            {
                mayUpload = runtimeUploadAllowed();
            }
            catch
            {
                // Runtime attribution checks fail closed.
                mayUpload = false;
            }

            if (mayUpload) return true;

            var reschedule = false;
            long version = 0;
            lock (sync)
            {
                wakeRequested = false;
                reschedule = enabled
                    && !suspended
                    && !disposed
                    && ownershipLease is not null;
                if (reschedule) version = nextScheduleVersionLocked();
            }

            if (reschedule) schedule(startupDelay, version);
            return false;
        }

        private bool tryDequeueReadyMessage(
            CancellationToken cancellationToken,
            out EddnQueuedMessage? next,
            out CancellationTokenSource? combined,
            out TimeSpan? nextDelay,
            out long version)
        {
            next = null;
            combined = null;
            nextDelay = null;
            version = 0;
            List<string> logs = [];
            lock (sync)
            {
                wakeRequested = false;
                if (!enabled
                    || suspended
                    || disposed
                    || ownershipLease is null)
                {
                    version = nextScheduleVersionLocked();
                    return false;
                }

                var now = utcNow();
                while (true)
                {
                    var candidate = nextDueLocked(now);
                    if (candidate == null)
                    {
                        nextDelay = computeNextDelayLocked(now);
                        version = nextScheduleVersionLocked();
                        break;
                    }

                    if (!isExpiredTimelyStationMessage(candidate, now))
                    {
                        next = candidate;
                        combined = CancellationTokenSource.CreateLinkedTokenSource(
                            shutdown.Token,
                            activityCancellation.Token,
                            cancellationToken);
                        break;
                    }

                    removePendingLocked(candidate, logs);
                    logs.Add($"EDDN dropped stale {eventName(candidate)} snapshot without uploading.");
                }
            }

            writeLogs(logs);
            return next != null;
        }

        private bool applyUploadOutcome(
            EddnQueuedMessage next,
            EddnUploadResult? result,
            Exception? failure,
            out TimeSpan? nextDelay,
            out bool shouldStopTimer,
            out long version)
        {
            nextDelay = null;
            shouldStopTimer = false;
            version = 0;
            var retry = failure != null || result?.isRetryable == true;
            List<string> logs = [];
            lock (sync)
            {
                if (!enabled || suspended || disposed)
                {
                    return false;
                }

                if (!pending.Any(item => item.id == next.id)) return true;
                if (retry)
                {
                    next.attempts++;
                    var retryAt = utcNow() + getRetryDelay(next.attempts);
                    next.nextAttempt = retryAt;
                    persistMessage(next, out var persistenceLog);
                    if (persistenceLog != null) logs.Add(persistenceLog);
                    var detail = failure?.Message
                        ?? result?.responseDetail
                        ?? result?.reasonPhrase
                        ?? "request failed";
                    logs.Add($"EDDN upload for {eventName(next)} will retry after {retryAt:u}: {singleLine(detail)}");
                    nextDelay = computeNextDelayLocked(utcNow());
                    shouldStopTimer = !nextDelay.HasValue;
                    version = nextScheduleVersionLocked();
                }
                else
                {
                    removePendingLocked(next, logs);
                    if (result?.isSuccess == true)
                    {
                        var summary = successLogs.recordSuccess();
                        if (summary != null) logs.Add(summary);
                    }
                    else
                    {
                        var detail = result?.skipReason
                            ?? result?.responseDetail
                            ?? result?.reasonPhrase
                            ?? "request was rejected";
                        logs.Add($"EDDN dropped {eventName(next)} without retry: {singleLine(detail)}");
                    }
                }
            }

            // Logging can ultimately marshal to the UI. Never invoke it while
            // holding the queue lock or Settings can deadlock against this worker.
            writeLogs(logs);
            return true;
        }

        private void removePendingLocked(EddnQueuedMessage item, List<string> logs)
        {
            pending.RemoveAll(existing => existing.id == item.id);
            Volatile.Write(ref cachedPendingCount, pending.Count);
            var deleteLog = deleteMessage(item);
            if (deleteLog != null) logs.Add(deleteLog);
            if (pending.Count == 0)
            {
                if (loadingTruncated)
                {
                    pending = load(logs, continueTruncatedLoad: true);
                    Volatile.Write(ref cachedPendingCount, pending.Count);
                }
                else
                {
                    var cleanupLog = deleteStore(recordPurgeOnFailure: false);
                    if (cleanupLog != null && deleteLog == null) logs.Add(cleanupLog);
                }
            }
        }

        private void triggerProcessing()
        {
            if (disposed) return;
            processDue().ContinueWith(
                task => writeLog($"EDDN queue processing failed: {singleLine(task.Exception?.GetBaseException().Message)}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }

        private long nextScheduleVersionLocked()
        {
            return Interlocked.Increment(ref scheduleVersion);
        }

        private void schedule(TimeSpan delay, long expectedVersion)
        {
            if (disposed || !automaticProcessing) return;
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            lock (timerSync)
            {
                if (disposed || Volatile.Read(ref scheduleVersion) != expectedVersion) return;
                try
                {
                    timer.Change(delay, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException) when (disposed)
                {
                    // Dispose won the race after the check above.
                }
            }
        }

        private void stopTimer(long expectedVersion)
        {
            lock (timerSync)
            {
                if (disposed || Volatile.Read(ref scheduleVersion) != expectedVersion) return;
                try
                {
                    timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException) when (disposed)
                {
                    // Dispose won the race after the caller checked the queue state.
                }
            }
        }

        private TimeSpan? computeNextDelayLocked(DateTimeOffset now)
        {
            if (!enabled
                || suspended
                || ownershipLease is null
                || pending.Count == 0)
            {
                return null;
            }

            var delay = pending.Min(item => item.nextAttempt) - now;
            return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        }

        private EddnQueuedMessage? nextDueLocked(DateTimeOffset now)
        {
            // Give every new message one attempt in durable creation order.
            // Retried messages then use their own due time. This prevents one
            // persistently retryable message from blocking unrelated uploads.
            return pending
                .Where(item => item.nextAttempt <= now)
                .OrderBy(item => item.attempts == 0 ? 0 : 1)
                .ThenBy(item => item.attempts == 0 ? item.created : item.nextAttempt)
                .ThenBy(item => item.created)
                .FirstOrDefault();
        }

        private List<EddnQueuedMessage> load(
            List<string> messages,
            bool continueTruncatedLoad = false)
        {
            if (!continueTruncatedLoad) loadCycleIds.Clear();
            persistedBytes.Clear();
            storeBytes = 0;
            loadingTruncated = false;
            var loaded = loadMessageFiles(messages, loadCycleIds);
            foreach (var item in loaded) loadCycleIds.Add(item.id);
            if (!loadingTruncated) loadCycleIds.Clear();
            return loaded
                .OrderBy(item => item.created)
                .ToList();
        }

        private List<EddnQueuedMessage> loadMessageFiles(
            List<string> messages,
            HashSet<Guid> ids)
        {
            if (!Directory.Exists(storeFolder)) return [];

            var purgedFiles = loadPurgedFileNames();
            var remainingPurged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Keep only the oldest maximumPendingMessages entries in memory while scanning.
            var oldestHeap = new PriorityQueue<(EddnQueuedMessage item, long length), DateTimeOffset>(
                Comparer<DateTimeOffset>.Create((a, b) => b.CompareTo(a)));
            var seenIds = new HashSet<Guid>(ids);
            var hitMessageLimit = false;
            var expiredCount = 0;
            var now = utcNow();

            foreach (var path in Directory.EnumerateFiles(storeFolder, "*.json"))
            {
                var filename = Path.GetFileName(path);
                if (purgedFiles.Contains(filename))
                {
                    if (!tryDeleteFile(path))
                        remainingPurged.Add(filename);
                    continue;
                }

                try
                {
                    var length = new FileInfo(path).Length;
                    if (length <= 0)
                        throw new InvalidDataException("the queue contained an empty entry");

                    var item = JsonConvert.DeserializeObject<EddnQueuedMessage>(
                        File.ReadAllText(path));
                    if (!isValid(item) || !seenIds.Add(item!.id))
                        throw new InvalidDataException("the queue contained an invalid or duplicate entry");

                    if (isExpiredTimelyStationMessage(item!, now))
                    {
                        tryDeleteFile(path);
                        expiredCount++;
                        continue;
                    }

                    if (oldestHeap.Count < maximumPendingMessages)
                    {
                        oldestHeap.Enqueue((item, length), item.created);
                    }
                    else
                    {
                        hitMessageLimit = true;
                        if (oldestHeap.TryPeek(out var newestKept, out _)
                            && item.created < newestKept.item.created)
                        {
                            oldestHeap.DequeueEnqueue((item, length), item.created);
                        }
                    }
                }
                catch (Exception ex) when (
                    ex is IOException
                        or JsonException
                        or UnauthorizedAccessException
                        or InvalidDataException)
                {
                    quarantine(path, messages);
                    messages.Add($"EDDN could not load a pending upload: {ex.Message}");
                }
            }

            if (purgedFiles.Count > 0)
                updatePurgeMarker(remainingPurged);

            if (expiredCount > 0)
            {
                messages.Add(
                    $"EDDN dropped {expiredCount:N0} expired station snapshot(s) from the local queue.");
                if (oldestHeap.Count == 0 && remainingPurged.Count == 0 && !hitMessageLimit)
                    tryDeleteEmptyStoreFolder();
            }

            List<(EddnQueuedMessage item, long length)> candidates = [];
            while (oldestHeap.TryDequeue(out var entry, out _))
                candidates.Add(entry);

            List<EddnQueuedMessage> loaded = [];
            foreach (var candidate in candidates.OrderBy(candidate => candidate.item.created))
            {
                if (candidate.length > maximumStoreBytes - storeBytes)
                {
                    loadingTruncated = true;
                    messages.Add(
                        $"EDDN stopped loading pending uploads after reaching the {maximumStoreBytes / 1024 / 1024:N0} MiB storage limit; remaining files were left unchanged.");
                    break;
                }

                loaded.Add(candidate.item);
                persistedBytes[candidate.item.id] = candidate.length;
                storeBytes += candidate.length;
            }

            if (hitMessageLimit)
            {
                loadingTruncated = true;
                messages.Add(
                    $"EDDN stopped loading pending uploads after reaching the {maximumPendingMessages:N0}-message limit; remaining files were left unchanged.");
            }

            return loaded;
        }

        private bool persistMessage(EddnQueuedMessage message, out string? errorLog)
        {
            errorLog = null;
            try
            {
                Directory.CreateDirectory(storeFolder);
                var json = JsonConvert.SerializeObject(message, Formatting.None);
                var bytes = Encoding.UTF8.GetBytes(json);
                var previousBytes = persistedBytes.GetValueOrDefault(message.id);
                if (storeBytes - previousBytes + bytes.Length > maximumStoreBytes)
                {
                    errorLog =
                        $"EDDN did not grow its local queue beyond {maximumStoreBytes / 1024 / 1024:N0} MiB.";
                    return false;
                }

                var path = messagePath(message.id);
                var temporary = path + ".tmp";
                using (var file = new FileStream(
                    temporary,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.WriteThrough))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(flushToDisk: true);
                }

                File.Move(temporary, path, true);
                persistedBytes[message.id] = bytes.Length;
                storeBytes = storeBytes - previousBytes + bytes.Length;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errorLog = $"EDDN could not persist a pending upload: {ex.Message}";
                return false;
            }
        }

        private string? deleteMessage(EddnQueuedMessage message)
        {
            try
            {
                var path = messagePath(message.id);
                if (File.Exists(path)) File.Delete(path);
                var temporary = path + ".tmp";
                if (File.Exists(temporary)) File.Delete(temporary);
                storeBytes -= persistedBytes.GetValueOrDefault(message.id);
                persistedBytes.Remove(message.id);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"EDDN could not remove a delivered upload: {ex.Message}";
            }
        }

        private string? deleteStore(bool recordPurgeOnFailure)
        {
            string? firstError = null;
            HashSet<string> survivingJson = new(StringComparer.OrdinalIgnoreCase);

            if (Directory.Exists(storeFolder))
            {
                // Delete files individually first so one locked file never blocks deleting the rest.
                foreach (var path in Directory.EnumerateFiles(storeFolder))
                {
                    var filename = Path.GetFileName(path);
                    if (filename.Equals(purgeMarkerFilename, StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        firstError ??= ex.Message;
                        if (filename.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                            survivingJson.Add(filename);
                    }
                }

                if (survivingJson.Count == 0)
                {
                    try
                    {
                        Directory.Delete(storeFolder, recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        firstError ??= ex.Message;
                    }
                }
                else if (recordPurgeOnFailure)
                {
                    var existingPurged = loadPurgedFileNames();
                    existingPurged.UnionWith(survivingJson);
                    updatePurgeMarker(existingPurged);
                }
            }

            persistedBytes.Clear();
            loadCycleIds.Clear();
            storeBytes = 0;
            loadingTruncated = false;

            return firstError == null
                ? null
                : $"EDDN could not remove its local queue cleanly: {firstError}";
        }

        private HashSet<string> loadPurgedFileNames()
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(purgeMarkerPath)) return result;
            try
            {
                foreach (var line in File.ReadAllLines(purgeMarkerPath))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        result.Add(line.Trim());
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // If unreadable, proceed without blocking unrelated queue files.
            }

            return result;
        }

        private void updatePurgeMarker(HashSet<string> filenames)
        {
            try
            {
                if (filenames.Count == 0)
                {
                    if (File.Exists(purgeMarkerPath)) File.Delete(purgeMarkerPath);
                    return;
                }

                Directory.CreateDirectory(storeFolder);
                var temporary = purgeMarkerPath + ".tmp";
                var bytes = Encoding.UTF8.GetBytes(string.Join('\n', filenames));
                using (var file = new FileStream(
                    temporary,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.WriteThrough))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(flushToDisk: true);
                }

                File.Move(temporary, purgeMarkerPath, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort revocation marker update.
            }
        }

        private static bool isExpiredTimelyStationMessage(
            EddnQueuedMessage message,
            DateTimeOffset now)
        {
            if (!EddnTransport.isTimelyStationSchema(message.schemaRef))
                return false;

            var referenceTime = EddnMessageSanitizer.getEventTimestamp(message.message)
                ?? message.created;
            return now - referenceTime > EddnTransport.TimelyStationMaxAge;
        }

        private void tryDeleteEmptyStoreFolder()
        {
            try
            {
                if (Directory.Exists(storeFolder)
                    && !Directory.EnumerateFileSystemEntries(storeFolder).Any())
                {
                    Directory.Delete(storeFolder, recursive: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of an empty queue directory.
            }
        }

        private static bool tryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private void clearPendingStateLocked()
        {
            pending.Clear();
            persistedBytes.Clear();
            loadCycleIds.Clear();
            storeBytes = 0;
            loadingTruncated = false;
            Volatile.Write(ref cachedPendingCount, 0);
        }

        private string messagePath(Guid id)
        {
            return Path.Combine(storeFolder, id.ToString("N") + ".json");
        }

        private static void quarantine(string path, List<string> messages)
        {
            if (Debugger.IsAttached) Debugger.Break();
            var backup = path
                + ".bad-"
                + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-"
                + Guid.NewGuid().ToString("N");
            try
            {
                File.Move(path, backup);
                messages.Add($"EDDN moved an unreadable queue entry to: {backup}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                messages.Add($"EDDN could not preserve an unreadable queue entry: {ex.Message}");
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
                // Diagnostics must never stop or poison the durable upload queue.
            }
        }

        private void writeLogs(IEnumerable<string> messages)
        {
            foreach (var message in messages)
                writeLog(message);
        }

        private bool tryAcquireOwnershipLocked(List<string> messages)
        {
            if (ownershipLease is not null) return true;
            try
            {
                var folder = Path.GetDirectoryName(ownershipPath);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                ownershipLease = new FileStream(
                    ownershipPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
                pending = load(messages);
                Volatile.Write(ref cachedPendingCount, pending.Count);
                if (ownershipWarningReported)
                {
                    messages.Add(
                        "EDDN acquired the local outbox after the other SrvSurvey instance released it.");
                    ownershipWarningReported = false;
                }

                return true;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                if (!ownershipWarningReported)
                {
                    messages.Add(
                        "EDDN uploads are paused because another SrvSurvey instance owns the local outbox.");
                    ownershipWarningReported = true;
                }

                return false;
            }
        }

        private CancellationTokenSource replaceActivityCancellationLocked()
        {
            var previous = activityCancellation;
            activityCancellation = new CancellationTokenSource();
            return previous;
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

        private void releaseOwnershipIfIdle()
        {
            if (!processing.Wait(0)) return;
            try
            {
                releaseOwnershipIfInactive();
            }
            finally
            {
                processing.Release();
            }
        }

        private void releaseOwnershipIfInactive()
        {
            FileStream? lease;
            lock (sync)
            {
                if (enabled && !disposed) return;
                lease = ownershipLease;
                ownershipLease = null;
            }

            lease?.Dispose();
        }

        private static bool isValid(EddnQueuedMessage? message)
        {
            // Companion schemas (commodity/3, outfitting/2-3, shipyard/2) omit "event"
            // from their wire body; validate the envelope and universal timestamp instead.
            return message is not null
                && message.id != Guid.Empty
                && message.created != default
                && message.nextAttempt != default
                && message.attempts >= 0
                && EddnTransport.isLiveSchemaReference(message.schemaRef)
                && message.header is not null
                && !string.IsNullOrWhiteSpace(message.header.uploaderID)
                && message.message is { Count: > 0 }
                && !string.IsNullOrWhiteSpace(
                    message.message.Value<string>("timestamp"));
        }

        private static string getOwnershipPath(string filepath)
        {
            var normalizedPath = Path.GetFullPath(filepath);
            if (OperatingSystem.IsWindows())
                normalizedPath = normalizedPath.ToUpperInvariant();

            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath)));
            return Path.Combine(
                Path.GetTempPath(),
                "SrvSurvey",
                "eddn-outbox-locks",
                hash + ".lock");
        }

        private static TimeSpan getRetryDelay(int attempts)
        {
            var multiplier = Math.Pow(2, Math.Clamp(attempts - 1, 0, 10));
            var delay = TimeSpan.FromTicks((long)(minimumRetryDelay.Ticks * multiplier));
            return delay > maximumRetryDelay ? maximumRetryDelay : delay;
        }

        private static string eventName(EddnQueuedMessage message)
        {
            return message.message.Value<string>("event")
                ?? message.schemaRef.Split('/').Reverse().Skip(1).FirstOrDefault()
                ?? "message";
        }

        private static string singleLine(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "request failed";
            var text = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return text.Length <= EddnTransport.MaximumResponseDetailBytes
                ? text
                : text[..EddnTransport.MaximumResponseDetailBytes];
        }

        private sealed class SuccessLogAggregator
        {
            private readonly Lock sync = new();
            private readonly Func<DateTimeOffset> utcNow;
            private readonly TimeSpan interval;
            private DateTimeOffset? windowStartedAt;
            private long count;

            internal SuccessLogAggregator(Func<DateTimeOffset> utcNow, TimeSpan interval)
            {
                this.utcNow = utcNow;
                this.interval = interval > TimeSpan.Zero ? interval : defaultSuccessLogInterval;
            }

            internal string? recordSuccess()
            {
                lock (sync)
                {
                    var now = utcNow();
                    if (windowStartedAt is { } startedAt && now - startedAt >= interval)
                    {
                        var completed = count;
                        windowStartedAt = now;
                        count = 1;
                        return completed > 0
                            ? $"EDDN uploaded {completed:N0} message(s) in the previous 15-minute activity window."
                            : null;
                    }

                    windowStartedAt ??= now;
                    count++;
                    return null;
                }
            }

            internal string? flushSummary()
            {
                lock (sync)
                {
                    if (count <= 0) return null;
                    var completed = count;
                    count = 0;
                    windowStartedAt = null;
                    return $"EDDN uploaded {completed:N0} message(s) in the active session window.";
                }
            }
        }
    }
}
