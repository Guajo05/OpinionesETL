using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using OpinionesETL.Domain.Models;
using OpinionesETL.Infrastructure.Common;

namespace OpinionesETL.Infrastructure.Loaders;

public sealed class DimensionLoader
{
    private readonly string _connectionString;
    private readonly ILogger<DimensionLoader> _logger;

    public DimensionLoader(string connectionString, ILogger<DimensionLoader> logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task LoadDimensionsAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("=== INICIANDO CARGA DE DIMENSIONES ===");

        var stagingFolder = PathResolver.Resolve("data/staging");

        await LoadClientesAsync(stagingFolder, cancellationToken);
        await LoadProductosAsync(stagingFolder, cancellationToken);
        await LoadFuentesAsync(stagingFolder, cancellationToken);

        _logger.LogInformation("=== CARGA DE DIMENSIONES COMPLETADA ===");
    }

    private async Task LoadClientesAsync(string folder, CancellationToken cancellationToken)
    {
        var file = Path.Combine(folder, "csv_clients.json");
        if (!File.Exists(file)) return;

        var result = await ReadStagingFileAsync(file, cancellationToken);
        if (result is null) return;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        int insertados = 0;
        foreach (var row in result.Records)
        {
            var idOrigen = row.GetValueOrDefault("IdCliente");
            var nombre = row.GetValueOrDefault("Nombre") ?? "Desconocido";
            var email = row.GetValueOrDefault("Email");
            var pais = row.GetValueOrDefault("Pais");
            var ciudad = row.GetValueOrDefault("Ciudad");
            var edadStr = row.GetValueOrDefault("Edad");
            var tipoCliente = row.GetValueOrDefault("TipoCliente");

            if (string.IsNullOrEmpty(idOrigen)) continue;
            var numericPart = new string(idOrigen.Where(char.IsDigit).ToArray());
            if (!int.TryParse(numericPart, out var idInt)) continue;

            // Calcular Grupo de Edad
            byte? edad = null;
            string? grupoEdad = null;
            if (byte.TryParse(edadStr, out var e))
            {
                edad = e;
                if (e < 25) grupoEdad = "18-24";
                else if (e < 35) grupoEdad = "25-34";
                else if (e < 45) grupoEdad = "35-44";
                else if (e < 55) grupoEdad = "45-54";
                else grupoEdad = "55+";
            }

            var query = @"
                IF NOT EXISTS (SELECT 1 FROM Dim_Cliente WHERE IdClienteOrigen = @IdOrigen)
                BEGIN
                    INSERT INTO Dim_Cliente (IdClienteOrigen, Nombre, Email, Pais, Ciudad, Edad, GrupoEdad, TipoCliente)
                    VALUES (@IdOrigen, @Nombre, @Email, @Pais, @Ciudad, @Edad, @GrupoEdad, @TipoCliente)
                END";

            await using var cmd = new SqlCommand(query, connection);
            cmd.Parameters.AddWithValue("@IdOrigen", idInt);
            cmd.Parameters.AddWithValue("@Nombre", nombre);
            cmd.Parameters.AddWithValue("@Email", (object?)email ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Pais", (object?)pais ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Ciudad", (object?)ciudad ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Edad", (object?)edad ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@GrupoEdad", (object?)grupoEdad ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@TipoCliente", (object?)tipoCliente ?? DBNull.Value);

            insertados += await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        _logger.LogInformation("[DW] Dim_Cliente: {Count} nuevos registros insertados", insertados);
    }

    private async Task LoadProductosAsync(string folder, CancellationToken cancellationToken)
    {
        var file = Path.Combine(folder, "csv_products.json");
        if (!File.Exists(file)) return;

        var result = await ReadStagingFileAsync(file, cancellationToken);
        if (result is null) return;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        int insertados = 0;
        foreach (var row in result.Records)
        {
            var idOrigen = row.GetValueOrDefault("IdProducto");
            var nombre = row.GetValueOrDefault("Nombre") ?? "Desconocido";
            var categoria = row.GetValueOrDefault("Categoria") ?? row.GetValueOrDefault("Categoría") ?? "General";

            if (string.IsNullOrEmpty(idOrigen)) continue;
            var numericPart = new string(idOrigen.Where(char.IsDigit).ToArray());
            if (!int.TryParse(numericPart, out var idInt)) continue;

            var query = @"
                IF NOT EXISTS (SELECT 1 FROM Dim_Producto WHERE IdProductoOrigen = @IdOrigen)
                BEGIN
                    INSERT INTO Dim_Producto (IdProductoOrigen, Nombre, Categoria)
                    VALUES (@IdOrigen, @Nombre, @Categoria)
                END";

            await using var cmd = new SqlCommand(query, connection);
            cmd.Parameters.AddWithValue("@IdOrigen", idInt);
            cmd.Parameters.AddWithValue("@Nombre", nombre);
            cmd.Parameters.AddWithValue("@Categoria", categoria);

            insertados += await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        _logger.LogInformation("[DW] Dim_Producto: {Count} nuevos registros insertados", insertados);
    }

    private async Task LoadFuentesAsync(string folder, CancellationToken cancellationToken)
    {
        var file = Path.Combine(folder, "csv_fuente_datos.json");
        if (!File.Exists(file)) return;

        var result = await ReadStagingFileAsync(file, cancellationToken);
        if (result is null) return;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        int insertados = 0;
        foreach (var row in result.Records)
        {
            var tipo = row.GetValueOrDefault("TipoFuente") ?? "CSV";
            var canal = row.GetValueOrDefault("Canal") ?? "General";

            var query = @"
                IF NOT EXISTS (SELECT 1 FROM Dim_Fuente WHERE TipoFuente = @Tipo AND Canal = @Canal)
                BEGIN
                    INSERT INTO Dim_Fuente (TipoFuente, Canal)
                    VALUES (@Tipo, @Canal)
                END";

            await using var cmd = new SqlCommand(query, connection);
            cmd.Parameters.AddWithValue("@Tipo", tipo);
            cmd.Parameters.AddWithValue("@Canal", canal);

            insertados += await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        _logger.LogInformation("[DW] Dim_Fuente: {Count} nuevos registros insertados", insertados);
    }

    private async Task<ExtractionResult?> ReadStagingFileAsync(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            var json = await File.ReadAllTextAsync(filePath, cancellationToken);
            return JsonSerializer.Deserialize<ExtractionResult>(json);
        }
        catch
        {
            return null;
        }
    }
}