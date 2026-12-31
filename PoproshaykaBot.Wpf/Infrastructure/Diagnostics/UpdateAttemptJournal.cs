using KeepShell.Updates;
using KeepShell.Updates.Wpf;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Infrastructure;
using PoproshaykaBot.Wpf.Bootstrap;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AtomicFile = PoproshaykaBot.Core.Infrastructure.Persistence.AtomicFile;

namespace PoproshaykaBot.Wpf.Infrastructure.Diagnostics;

public sealed class UpdateAttemptJournal(ILogger<UpdateAttemptJournal> logger, string? filePath = null, Guid? runId = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _filePath = filePath ?? AppPaths.Combine("update-attempt.json");
    private readonly Lock _sync = new();
    private Attempt? _current;
    private bool _restored;
    private int _lastCoordinatorStage;

    public void OpenDialog(UpdateCandidate? candidate, PendingUpdate? pending)
    {
        Change(candidate, pending, attempt => attempt with { Action = ActionKind.OpenedDialog });
    }

    public void CloseDialog(UpdateCandidate? candidate, PendingUpdate? pending, UpdateDetailsAction action)
    {
        Change(candidate, pending, attempt => attempt with
        {
            Action = action switch
            {
                UpdateDetailsAction.Install => ActionKind.Install,
                UpdateDetailsAction.OpenReleasePage => ActionKind.OpenReleasePage,
                UpdateDetailsAction.Reveal => ActionKind.Reveal,
                _ => ActionKind.Dismiss,
            },
            Stage = attempt.Stage < StageKind.DialogShown ? StageKind.DialogShown : attempt.Stage,
            Result = action == UpdateDetailsAction.Install ? ResultKind.InProgress
                : pending is not null ? ResultKind.WaitingForExit : ResultKind.Dismissed,
        });
    }

    public void Observe(IUpdateCoordinator coordinator)
    {
        var stage = coordinator.Stage;
        var previous = (UpdateStage)Interlocked.Exchange(ref _lastCoordinatorStage, (int)stage);
        if (stage == UpdateStage.Available)
        {
            Change(coordinator.Candidate, null, attempt => previous == UpdateStage.Downloading
                ? attempt with { Result = ResultKind.Interrupted }
                : attempt);
        }
        else if (stage == UpdateStage.Downloading)
        {
            Change(coordinator.Candidate, null, attempt => attempt with
            {
                Action = attempt.Action == ActionKind.Install ? ActionKind.Install : ActionKind.AutomaticDownload,
                Result = ResultKind.InProgress,
                Failure = null,
            });
        }
        else if (stage == UpdateStage.ReadyToApply)
        {
            Change(coordinator.Candidate, coordinator.PreparedUpdate, attempt => attempt with
            {
                Stage = StageKind.VerifiedAndPrepared,
                Result = ResultKind.WaitingForExit,
            });
        }
        else if (stage == UpdateStage.Failed)
        {
            Change(coordinator.Candidate, null, attempt => attempt with
            {
                Result = ResultKind.Failed,
                Failure = coordinator.Error,
            });
        }
    }

    public void BeforeSwap(PendingUpdate pending)
    {
        Change(null, pending, attempt => attempt with
        {
            Action = attempt.Action == ActionKind.Install ? ActionKind.Install : ActionKind.ApplyOnExit,
            Result = ResultKind.InProgress,
            Failure = null,
        });
    }

    public void Swapped(PendingUpdate pending)
    {
        Change(null, pending, attempt => attempt with { Stage = StageKind.ExecutableReplaced });
    }

    public void Failed(PendingUpdate pending)
    {
        Change(null, pending, attempt => attempt with { Result = ResultKind.Failed });
    }

    public void Launched(Version version)
    {
        var target = UpdateVersioning.FormatForDisplay(version);
        lock (_sync)
        {
            if (ReadLocked() is { Stage: StageKind.ExecutableReplaced, Result: ResultKind.InProgress } attempt
                && attempt.TargetVersion == target)
            {
                WriteLocked(attempt with { Stage = StageKind.NewVersionRendered, Result = ResultKind.Completed });
            }
        }
    }

    internal (string? Text, Guid? RunId, DateTimeOffset? Timestamp, bool ReadError) ReadDiagnostic()
    {
        lock (_sync)
        {
            try
            {
                var attempt = ReadFile();
                return attempt is null ? (null, null, null, true)
                    : (JsonSerializer.Serialize(attempt, JsonOptions), attempt.RunId, attempt.Timestamp, false);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return default;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(exception, "Не удалось прочитать запись об обновлении");
                return (null, null, null, true);
            }
        }
    }

    private void Change(UpdateCandidate? candidate, PendingUpdate? pending, Func<Attempt, Attempt> transition)
    {
        var targetVersion = candidate?.Version;
        if (targetVersion is null && !Version.TryParse(pending?.Version, out targetVersion))
        {
            return;
        }

        var target = UpdateVersioning.FormatForDisplay(targetVersion);
        lock (_sync)
        {
            var existing = ReadLocked();
            var attempt = existing is not null && existing.TargetVersion == target
                ? existing
                : new Attempt(AppInfo.Version, target, Path.GetFileName(candidate?.Variant.AssetName),
                    ActionKind.None, pending is null ? StageKind.ReleaseSelected : StageKind.VerifiedAndPrepared,
                    ResultKind.InProgress);
            if (attempt.Asset is null && candidate is not null)
            {
                attempt = attempt with { Asset = Path.GetFileName(candidate.Variant.AssetName) };
            }
            var updated = transition(attempt);
            if (updated != existing)
            {
                WriteLocked(updated);
            }
        }
    }

    private Attempt? ReadLocked()
    {
        if (_restored)
        {
            return _current;
        }

        _restored = true;
        try
        {
            _current = ReadFile();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(exception, "Не удалось прочитать запись об обновлении");
        }

        return _current;
    }

    private Attempt? ReadFile()
    {
        using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<Attempt>(stream, JsonOptions);
    }

    private void WriteLocked(Attempt updated)
    {
        try
        {
            updated = updated with { RunId = runId, Timestamp = DateTimeOffset.UtcNow };
            AtomicFile.Save(_filePath, JsonSerializer.Serialize(updated, JsonOptions), keepBackup: false);
            _current = updated;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Не удалось записать этап обновления");
        }
    }

    private sealed record Attempt(string SourceVersion, string TargetVersion, string? Asset,
        ActionKind Action, StageKind Stage, ResultKind Result, string? Failure = null,
        Guid? RunId = null, DateTimeOffset? Timestamp = null);

    private enum ActionKind
    {
        None = 0,
        OpenedDialog = 1,
        Install = 2,
        Dismiss = 3,
        AutomaticDownload = 4,
        OpenReleasePage = 5,
        ApplyOnExit = 6,
        Reveal = 7,
    }

    private enum StageKind
    {
        None = 0,
        ReleaseSelected = 1,
        DialogShown = 2,
        VerifiedAndPrepared = 3,
        ExecutableReplaced = 4,
        NewVersionRendered = 5,
    }

    private enum ResultKind
    {
        None = 0,
        InProgress = 1,
        WaitingForExit = 2,
        Dismissed = 3,
        Failed = 4,
        Completed = 5,
        Interrupted = 6,
    }
}
