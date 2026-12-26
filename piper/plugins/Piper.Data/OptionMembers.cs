using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Piper.Runtime;

namespace Piper.Data;

/// <summary>
/// Reads an optional column in SQL: <c>i.who ?? "nobody"</c>, which the compiler writes as
/// <c>i.who.IsSome ? i.who.Value : "nobody"</c>. <c>IsSome</c> is <c>IS NOT NULL</c>, and <c>Value</c> the column itself, as the
/// type it holds. EF Core gives what's beside a value in SQL the value's own converter, and the column's is an Option's, so
/// without this <c>"nobody"</c> would be converted as if it were one.
/// </summary>
internal sealed class OptionMembers(ISqlExpressionFactory sql, IRelationalTypeMappingSource mappings) : IMemberTranslatorPlugin, IMemberTranslator
{
    public IEnumerable<IMemberTranslator> Translators => [this];

    public SqlExpression? Translate(SqlExpression? instance, MemberInfo member, Type returnType, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (instance is null || member.DeclaringType is not { IsGenericType: true } type || type.GetGenericTypeDefinition() != typeof(Option<>))
            return null;
        if (member.Name == nameof(Option<int>.IsSome))
            return sql.IsNotNull(instance);
        if (member.Name != nameof(Option<int>.Value) || Mapping(returnType) is not { } mapping)
            return null;
        // The same column, read as another type, so an index on it still serves.
        return instance is ColumnExpression { TypeMapping: { } stored } column
            ? new ColumnExpression(column.Name, column.TableAlias, returnType, mapping.WithStoreTypeAndSize(stored.StoreType, stored.Size), column.IsNullable)
            : new SqlUnaryExpression(System.Linq.Expressions.ExpressionType.Convert, instance, returnType, mapping);
    }

    /// <summary>How a value is stored: a newtype as its value and an enum as its variant's name (see <see cref="PiperModel.Conventions(ModelConfigurationBuilder, DbContext)"/>).</summary>
    private RelationalTypeMapping? Mapping(Type type)
    {
        var (stored, converter) =
            PiperEnumConverter.IsFieldlessPiperEnum(type) ? (typeof(string), typeof(PiperEnumConverter<>).MakeGenericType(type))
            : PiperNewtype.ValueType(type) is { } value ? (value, typeof(PiperNewtypeConverter<,>).MakeGenericType(type, value))
            : (type, null);
        return converter is null
            ? mappings.FindMapping(type)
            : (RelationalTypeMapping?)mappings.FindMapping(stored)?.WithComposedConverter((ValueConverter)Activator.CreateInstance(converter)!);
    }
}

/// <summary>Gives EF Core <see cref="OptionMembers"/>, as a provider's own plugins are given.</summary>
internal sealed class PiperOptionsExtension : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) =>
        new EntityFrameworkRelationalServicesBuilder(services).TryAdd<IMemberTranslatorPlugin, OptionMembers>();

    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "";

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
        }
    }
}
