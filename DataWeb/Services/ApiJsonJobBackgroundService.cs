using System.Collections.Concurrent;
using DataWeb.Domain.Entities;
using DataWeb.Infrastructure.Repositories;
using DataWeb.Models;
using DataWeb.Parsers;
using Microsoft.Extensions.Options;

namespace DataWeb.Services;

public class ApiJsonJobBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ApiJsonJobBackgroundService> _logger;
    private readonly SemaphoreSlim _semaphore;
    private readonly ConcurrentDictionary<string, byte> _emAndamento = new();

    public ApiJsonJobBackgroundService(
        IServiceProvider serviceProvider,
        ILogger<ApiJsonJobBackgroundService> logger,
        IConfiguration configuration)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        var maxConcorrencia = configuration.GetValue<int>("Processamento:MaxConcorrencia", 2);
        _semaphore = new SemaphoreSlim(Math.Max(1, maxConcorrencia));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecuperarJobsOrfaosAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RecuperarJobsOrfaosAsync(stoppingToken);
                await ProcessarProximoJobAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro no processamento de jobs JSON");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task RecuperarJobsOrfaosAsync(CancellationToken ct)
    {
        using var scope = _serviceProvider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var reenfileirados = await repository.RequeueOrphanProcessandoApiJsonJobsAsync(_emAndamento.Keys.ToList());
        if (reenfileirados > 0)
        {
            _logger.LogWarning(
                "Reenfileirados {Count} job(s) JSON órfãos em processando (sem worker ativo)",
                reenfileirados);
        }
    }

    private async Task ProcessarProximoJobAsync(CancellationToken ct)
    {
        if (!await _semaphore.WaitAsync(0, ct))
            return;

        var claimed = false;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
            var pending = await repository.GetPendingApiJsonJobsAsync();
            var job = pending.FirstOrDefault(j => !_emAndamento.ContainsKey(j.Id));
            if (job == null)
                return;

            if (!_emAndamento.TryAdd(job.Id, 0))
                return;

            claimed = true;
            var jobId = job.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessarJobAsync(jobId, ct);
                }
                finally
                {
                    _emAndamento.TryRemove(jobId, out _);
                    _semaphore.Release();
                }
            }, CancellationToken.None);
        }
        finally
        {
            if (!claimed)
                _semaphore.Release();
        }
    }

    private async Task ProcessarJobAsync(string jobId, CancellationToken ct)
    {
        using var scope = _serviceProvider.CreateScope();
        var jobService = scope.ServiceProvider.GetRequiredService<IApiJsonJobService>();
        var useCase = scope.ServiceProvider.GetRequiredService<IConsultaUseCase>();
        var parser = scope.ServiceProvider.GetRequiredService<IDatajudParser>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<ProcessamentoOptions>>().Value;

        if (!await jobService.TentarMarcarComoProcessandoAsync(jobId, ct))
            return;

        _logger.LogInformation("Iniciando job JSON {JobId}", jobId);

        try
        {
            var cnjs = await jobService.ObterCnjsDoJobAsync(jobId, ct);
            if (cnjs.Count == 0)
            {
                await jobService.MarcarComoErroAsync(jobId, "Nenhum CNJ encontrado no job", ct);
                return;
            }

            var progresso = new Progress<int>(cnjsProcessados =>
            {
                _ = AtualizarProgressoAsync(jobId, cnjsProcessados);
            });

            using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timeoutMin = Math.Max(1, options.JobTimeoutMinutes);
            jobCts.CancelAfter(TimeSpan.FromMinutes(timeoutMin));

            var respostasJson = await useCase.ConsultarPorCnjsAsync(
                cnjs,
                options.Paralelismo,
                jobCts.Token,
                progresso);

            var linhas = parser.ExtrairLinhas(respostasJson);
            var resultado = ProcessarCnjsJsonResponse.Criar(cnjs.Count, linhas);

            await jobService.MarcarComoConcluidoAsync(jobId, resultado, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var msg = $"Timeout do job após {options.JobTimeoutMinutes} minuto(s)";
            _logger.LogError("Job JSON {JobId} estourou o timeout", jobId);
            await jobService.MarcarComoErroAsync(jobId, msg, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao processar job JSON {JobId}", jobId);
            await jobService.MarcarComoErroAsync(jobId, ex.Message, CancellationToken.None);
        }
    }

    private async Task AtualizarProgressoAsync(string jobId, int cnjsProcessados)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var jobService = scope.ServiceProvider.GetRequiredService<IApiJsonJobService>();
            await jobService.AtualizarProgressoAsync(jobId, cnjsProcessados);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao atualizar progresso do job {JobId}", jobId);
        }
    }
}
