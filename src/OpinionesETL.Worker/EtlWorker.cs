using System.Diagnostics;
using OpinionesETL.Application.Interfaces;
using OpinionesETL.Infrastructure.Loaders;
using OpinionesETL.Infrastructure.Staging;

namespace OpinionesETL.Worker;

public sealed class EtlWorker : BackgroundService
{
    private readonly ILogger<EtlWorker> _logger;
    private readonly IEnumerable<IExtractor> _extractors;
    private readonly StagingWriter _stagingWriter;
    private readonly DimensionLoader _dimensionLoader;
    private readonly FactLoader _factLoader;
    private readonly IHostApplicationLifetime _lifetime;

    public EtlWorker(
        ILogger<EtlWorker> logger,
        IEnumerable<IExtractor> extractors,
        StagingWriter stagingWriter,
        DimensionLoader dimensionLoader,
        FactLoader factLoader,
        IHostApplicationLifetime lifetime)
    {
        _logger = logger;
        _extractors = extractors;
        _stagingWriter = stagingWriter;
        _dimensionLoader = dimensionLoader;
        _factLoader = factLoader;
        _lifetime = lifetime;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var totalStopwatch = Stopwatch.StartNew();
        _logger.LogInformation("=== INICIANDO PROCESO ETL COMPLETO ===");

        try
        {
            _logger.LogInformation("--- FASE 1: EXTRACCIÓN ---");
            var extractionTasks = _extractors.Select(async extractor =>
            {
                _logger.LogInformation("Iniciando extractor: {Source}", extractor.SourceName);
                var results = await extractor.ExtractAsync(stoppingToken);

                foreach (var result in results)
                {
                    await _stagingWriter.WriteAsync(result, stoppingToken);
                }
                return results;
            });

            var allResults = await Task.WhenAll(extractionTasks);

            var totalRecords = allResults.SelectMany(r => r).Sum(r => r.Count);
            _logger.LogInformation("Extracción finalizada: {TotalRecords} registros en {Elapsed} ms",
                totalRecords, totalStopwatch.ElapsedMilliseconds);

            _logger.LogInformation("--- FASE 2: CARGA DE DIMENSIONES ---");
            await _dimensionLoader.LoadDimensionsAsync(stoppingToken);

            _logger.LogInformation("--- FASE 3: CARGA DE HECHOS ---");
            await _factLoader.LoadFactsAsync(stoppingToken);

            totalStopwatch.Stop();
            _logger.LogInformation("=== PROCESO ETL COMPLETADO EN {Elapsed} ms ===", totalStopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error crítico durante el proceso ETL");
        }
        finally
        {
            _lifetime.StopApplication();
        }
    }
}