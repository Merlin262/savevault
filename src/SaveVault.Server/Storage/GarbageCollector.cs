namespace SaveVault.Server.Storage;

/// <summary>
/// Limpeza periódica de blobs órfãos. A limpeza feita ao apagar snapshots poupa blobs com menos de 1 hora
/// (podem ser de um upload em andamento); sem esta rotina eles ficariam no disco até a próxima remoção.
/// </summary>
public sealed class GarbageCollector(SnapshotStore store, ILogger<GarbageCollector> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await store.CollectGarbageAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Falha na limpeza periódica de blobs");
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
