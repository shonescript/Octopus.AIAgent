using Octopus.App.Localization;

namespace Octopus.App.AgentGui.Live;

public sealed partial class AwAcpSessionController
{
    internal async Task<bool> StopFreeHandJobAsync(string jobId)
    {
        if (_disposed || _transport is not AwAcpAgentTransport { FreeHandSession: { } session }) return false;
        try
        {
            return await session.StopJobAsync(jobId).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            PostOnUi(() =>
            {
                if (!_disposed && (_transport as AwAcpAgentTransport)?.FreeHandSession == session)
                {
                    State.ErrorBanner = AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashStopFailed);
                }
            });
            return false;
        }
    }

    private void RestoreFreeHandBackup() => _ = RestoreFreeHandBackupAsync(_lifetimeCts.Token);

    internal async Task RestoreFreeHandBackupAsync(CancellationToken cancellationToken)
    {
        if (_disposed || _transport is not AwAcpAgentTransport { FreeHandSession: { ContextDamaged: true } session }) return;
        try
        {
            await session.RestoreBackupAsync(cancellationToken).ConfigureAwait(false);
            RunOnUi(() =>
            {
                if (session.ContextDamaged || (_transport as AwAcpAgentTransport)?.FreeHandSession != session) return;
                State.Composer.FreeHandReadOnly = false;
                State.ErrorBanner = null;
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            RunOnUi(() =>
            {
                if (session.ContextDamaged && (_transport as AwAcpAgentTransport)?.FreeHandSession == session)
                {
                    State.ErrorBanner = AppLangResources.Get(AppLangResourceKind.FreeHandRestoreFailed);
                }
            });
        }
    }
}
