using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using OpinionesETL.Domain.Models;
using OpinionesETL.Infrastructure.Common;

namespace OpinionesETL.Infrastructure.Loaders;

public sealed class FactLoader
{
    private readonly string _connectionString;
    private readonly ILogger<FactLoader> _logger;

    // Diccionarios para mapear los IDs de origen a los IDs del DW
    private Dictionary<string, int> _dictClientes = new();
    private Dictionary<string, int> _dictProductos = new();
    private Dictionary<string, int> _dictFuentes = new();
    private Dictionary<string, int> _dictClasificaciones = new();

    public FactLoader(string connectionString, ILogger<FactLoader> logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task LoadFactsAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("=== INICIANDO CARGA DE TABLA DE HECHOS ===");

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        // 1. Cargar Dimensiones en Memoria para no saturar la BD
        await LoadDictionariesAsync(connection, cancellationToken);

        var stagingFolder = PathResolver.Resolve("data/staging");
        int totalInsertados = 0;

        // 2. Procesar los diferentes archivos del Staging
        totalInsertados += await ProcessFileAsync(connection, Path.Combine(stagingFolder, "db_web_reviews.json"), "Web", "Web", cancellationToken);
        totalInsertados += await ProcessFileAsync(connection, Path.Combine(stagingFolder, "api_social_comments.json"), "Red Social", "Social", cancellationToken);
        totalInsertados += await ProcessFileAsync(connection, Path.Combine(stagingFolder, "csv_surveys.json"), "CSV", "Encuesta", cancellationToken);

        _logger.LogInformation("=== CARGA DE HECHOS COMPLETADA: {Total} nuevos registros insertados ===", totalInsertados);
    }

    private async Task LoadDictionariesAsync(SqlConnection connection, CancellationToken ct)
    {
        // Clientes
        await using (var cmd = new SqlCommand("SELECT IdClienteOrigen, IdCliente FROM Dim_Cliente WHERE IdClienteOrigen IS NOT NULL", connection))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                _dictClientes[reader.GetInt32(0).ToString()] = reader.GetInt32(1);
        }

        // Productos
        await using (var cmd = new SqlCommand("SELECT IdProductoOrigen, IdProducto FROM Dim_Producto", connection))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                _dictProductos[reader.GetInt32(0).ToString()] = reader.GetInt32(1);
        }

        // Fuentes (Clave: "TipoFuente|Canal")
        await using (var cmd = new SqlCommand("SELECT TipoFuente, Canal, IdFuente FROM Dim_Fuente", connection))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var key = $"{reader.GetString(0)}|{reader.GetString(1)}";
                _dictFuentes[key] = reader.GetInt32(2);
            }
        }

        // Clasificaciones
        await using (var cmd = new SqlCommand("SELECT ValorSentimiento, IdClasificacion FROM Dim_Clasificacion", connection))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                _dictClasificaciones[reader.GetInt16(0).ToString()] = reader.GetInt32(1);
        }
    }

    private async Task<int> ProcessFileAsync(SqlConnection connection, string filePath, string tipoFuente, string defaultCanal, CancellationToken ct)
    {
        if (!File.Exists(filePath)) return 0;

        var json = await File.ReadAllTextAsync(filePath, ct);
        var result = JsonSerializer.Deserialize<ExtractionResult>(json);
        if (result?.Records == null) return 0;

        int insertados = 0;

        foreach (var row in result.Records)
        {
            // Extraer datos dependiendo de la fuente
            var idOrigen = row.GetValueOrDefault("IdComment") ?? row.GetValueOrDefault("IdOpinion") ?? row.GetValueOrDefault("IdSurvey") ?? Guid.NewGuid().ToString();
            var comentario = row.GetValueOrDefault("Comentario") ?? row.GetValueOrDefault("Texto") ?? "Sin comentario";
            var fechaStr = row.GetValueOrDefault("Fecha") ?? DateTime.Today.ToString("yyyy-MM-dd");
            var idProductoStr = row.GetValueOrDefault("IdProducto");
            var idClienteStr = row.GetValueOrDefault("IdCliente");

            // Obtener el puntaje (si existe)
            byte? puntaje = null;
            if (byte.TryParse(row.GetValueOrDefault("Puntaje") ?? row.GetValueOrDefault("Score"), out var p)) puntaje = p;

            // Validar Canal (si el JSON trae un canal específico como Instagram)
            var canalEspecifico = row.GetValueOrDefault("Fuente") ?? row.GetValueOrDefault("Canal") ?? defaultCanal;

            // Obtener Llaves Sustitutas (Surrogate Keys)
            int idProducto = GetProductId(idProductoStr);
            int idCliente = GetClientId(idClienteStr);
            int idFuente = GetFuenteId(tipoFuente, canalEspecifico, defaultCanal);
            int idClasificacion = GetClassificationId(comentario, puntaje);

            // Calcular IdTiempo (AAAAMMDD)
            int idTiempo = 19000101;
            if (DateTime.TryParse(fechaStr, out var fecha))
                idTiempo = int.Parse(fecha.ToString("yyyyMMdd"));

            // Clasificación para los indicadores (0 o 1)
            int esPositiva = idClasificacion == _dictClasificaciones["1"] ? 1 : 0;
            int esNegativa = idClasificacion == _dictClasificaciones["-1"] ? 1 : 0;
            int esNeutra = idClasificacion == _dictClasificaciones["0"] ? 1 : 0;

            // Insertar (Evitando duplicados)
            var query = @"
                IF NOT EXISTS (SELECT 1 FROM Fact_Opinion WHERE IdOpinionOrigen = @IdOrigen AND IdFuente = @IdFuente)
                BEGIN
                    INSERT INTO Fact_Opinion 
                    (IdTiempo, IdProducto, IdCliente, IdFuente, IdClasificacion, IdEvento, IdOpinionOrigen, Comentario, Puntaje, CantidadComentarios, EsPositiva, EsNegativa, EsNeutra)
                    VALUES 
                    (@IdTiempo, @IdProducto, @IdCliente, @IdFuente, @IdClasificacion, 0, @IdOrigen, @Comentario, @Puntaje, 1, @EsPositiva, @EsNegativa, @EsNeutra)
                END";

            await using var cmd = new SqlCommand(query, connection);
            cmd.Parameters.AddWithValue("@IdTiempo", idTiempo);
            cmd.Parameters.AddWithValue("@IdProducto", idProducto);
            cmd.Parameters.AddWithValue("@IdCliente", idCliente);
            cmd.Parameters.AddWithValue("@IdFuente", idFuente);
            cmd.Parameters.AddWithValue("@IdClasificacion", idClasificacion);
            cmd.Parameters.AddWithValue("@IdOrigen", idOrigen);
            cmd.Parameters.AddWithValue("@Comentario", comentario);
            cmd.Parameters.AddWithValue("@Puntaje", (object?)puntaje ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@EsPositiva", esPositiva);
            cmd.Parameters.AddWithValue("@EsNegativa", esNegativa);
            cmd.Parameters.AddWithValue("@EsNeutra", esNeutra);

            var filas = await cmd.ExecuteNonQueryAsync(ct);
            if (filas > 0) insertados++;
        }

        _logger.LogInformation("[DW] Fact_Opinion ({Fuente}): {Count} nuevos registros insertados", tipoFuente, insertados);
        return insertados;
    }

    // --- Métodos Auxiliares para Mapeo ---
    private int GetProductId(string? idOrigen)
    {
        if (string.IsNullOrEmpty(idOrigen)) return _dictProductos.Values.FirstOrDefault();
        var cleanId = idOrigen.Replace("P", "").Replace("0", "");
        return _dictProductos.TryGetValue(cleanId, out var id) ? id : _dictProductos.Values.FirstOrDefault();
    }

    private int GetClientId(string? idOrigen)
    {
        if (string.IsNullOrEmpty(idOrigen)) return 0; // 0 = Cliente Desconocido
        var cleanId = idOrigen.Replace("C", "").Replace("0", "");
        return _dictClientes.TryGetValue(cleanId, out var id) ? id : 0;
    }

    private int GetFuenteId(string tipo, string canal, string defaultCanal)
    {
        var key = $"{tipo}|{canal}";
        if (_dictFuentes.TryGetValue(key, out var id)) return id;
        // Si no existe el canal exacto (ej. Instagram), usamos el genérico
        return _dictFuentes.TryGetValue($"{tipo}|{defaultCanal}", out var defaultId) ? defaultId : _dictFuentes.Values.FirstOrDefault();
    }

    private int GetClassificationId(string texto, byte? puntaje)
    {
        // Regla simple: Si hay puntaje, usamos el puntaje. Si no, buscamos palabras clave.
        if (puntaje.HasValue)
        {
            if (puntaje >= 4) return _dictClasificaciones["1"]; // Positiva
            if (puntaje <= 2) return _dictClasificaciones["-1"]; // Negativa
            return _dictClasificaciones["0"]; // Neutra
        }

        var lower = texto.ToLowerInvariant();
        if (lower.Contains("malo") || lower.Contains("pésimo") || lower.Contains("no cumple")) return _dictClasificaciones["-1"];
        if (lower.Contains("bueno") || lower.Contains("excelente") || lower.Contains("gran")) return _dictClasificaciones["1"];

        return _dictClasificaciones["0"];
    }
}