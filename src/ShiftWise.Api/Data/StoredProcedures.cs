using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ShiftWise.Api.Common;
using ShiftWise.Api.Contracts;

namespace ShiftWise.Api.Data;

// Thin ADO.NET wrappers around the procedures in Data/Sql.
// Parameters are typed explicitly (datetime2, nvarchar(n)) so SQL Server can reuse
// one cached plan instead of compiling a new one for each parameter length.
public static class StoredProcedures
{
    public static async Task<List<HoursRow>> HoursReportAsync(
        this AppDbContext db, int companyId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        return await WithConnectionAsync(db, async connection =>
        {
            await using var cmd = new SqlCommand("dbo.usp_HoursReport", connection)
            {
                CommandType = CommandType.StoredProcedure
            };
            cmd.Parameters.Add("@CompanyId", SqlDbType.Int).Value = companyId;
            cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
            cmd.Parameters.Add("@To", SqlDbType.DateTime2).Value = to;

            var rows = new List<HoursRow>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new HoursRow(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetInt32(2),
                    (double)reader.GetDecimal(3)));
            }

            return rows;
        }, ct);
    }

    public static async Task<int> CreateShiftAsync(
        this AppDbContext db,
        int companyId,
        int employeeId,
        DateTime startsAt,
        DateTime endsAt,
        string position,
        string? notes,
        int maxShiftHours,
        CancellationToken ct = default)
    {
        return await WithConnectionAsync(db, async connection =>
        {
            await using var cmd = new SqlCommand("dbo.usp_CreateShift", connection)
            {
                CommandType = CommandType.StoredProcedure
            };
            cmd.Parameters.Add("@CompanyId", SqlDbType.Int).Value = companyId;
            cmd.Parameters.Add("@EmployeeId", SqlDbType.Int).Value = employeeId;
            cmd.Parameters.Add("@StartsAt", SqlDbType.DateTime2).Value = startsAt;
            cmd.Parameters.Add("@EndsAt", SqlDbType.DateTime2).Value = endsAt;
            cmd.Parameters.Add("@Position", SqlDbType.NVarChar, 60).Value = position;
            cmd.Parameters.Add("@Notes", SqlDbType.NVarChar, 500).Value = (object?)notes ?? DBNull.Value;
            cmd.Parameters.Add("@MaxShiftHours", SqlDbType.Int).Value = maxShiftHours;
            var id = cmd.Parameters.Add("@ShiftId", SqlDbType.Int);
            id.Direction = ParameterDirection.Output;

            try
            {
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqlException ex) when (ex.Number is 50400 or 50404 or 50409)
            {
                throw ex.Number switch
                {
                    50400 => AppException.BadRequest(ex.Message),
                    50404 => AppException.NotFound(ex.Message),
                    _ => AppException.Conflict(ex.Message)
                };
            }

            return (int)id.Value;
        }, ct);
    }

    private static async Task<T> WithConnectionAsync<T>(
        AppDbContext db, Func<SqlConnection, Task<T>> work, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened)
        {
            await connection.OpenAsync(ct);
        }

        try
        {
            return await work(connection);
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync();
            }
        }
    }
}
