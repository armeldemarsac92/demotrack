using System.Data;
using Dapper;

namespace Demotrack.Canonical;

internal sealed class PostgreSqlDateHandler : SqlMapper.TypeHandler<DateOnly>
{
    public override DateOnly Parse(object value) => value switch
    {
        DateOnly date => date,
        DateTime date => DateOnly.FromDateTime(date),
        _ => throw new DataException("La valeur PostgreSQL n’est pas une date.")
    };

    public override void SetValue(IDbDataParameter parameter, DateOnly value)
    {
        parameter.DbType = DbType.Date;
        parameter.Value = value;
    }
}
