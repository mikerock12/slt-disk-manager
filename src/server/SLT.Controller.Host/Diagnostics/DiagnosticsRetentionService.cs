namespace Slt.Controller;

public sealed class DiagnosticsRetentionService(Controller controller, ILogger<DiagnosticsRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            try { lock (controller.Gate) controller.Diagnostics.Cleanup(); }
            catch (Exception error) { logger.LogError(error, "Limpeza periódica de diagnósticos falhou; dados ativos foram preservados."); }
        }
    }
}
