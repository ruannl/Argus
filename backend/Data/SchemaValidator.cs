using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace argus.Server.Data;

/// <summary>
/// Checks the active model and isolation contract after history admission.
/// </summary>
public static class SchemaValidator
{
    // Frozen migration-one input. Append a new definition for any future change.
    internal const string FilteredMerchantKeyFunctionDefinition = """
        CREATE FUNCTION argus_merchant_key(description TEXT) RETURNS TEXT
        LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
            SELECT string_agg(token, ' ' ORDER BY ordinality)
            FROM (
                SELECT token, ordinality
                FROM unnest(regexp_split_to_array(lower(coalesce(description, '')), '[^a-z0-9]+'))
                     WITH ORDINALITY AS parts(token, ordinality)
                WHERE token <> ''
                  AND token !~ '^[0-9]+$'
                  AND token !~ '^(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)$'
                  AND token !~ '^(account|adjustment|adjustments|app|atm|balance|bank|card|cash|charge|charges|cheque|cr|credit|credits|debit|debits|deposit|deposits|dr|eft|electronic|fee|fees|fixed|for|from|fuel|immediate|instalment|instalments|instant|int|interest|internal|into|merchant|mobile|monthly|on|online|order|overdraft|payment|payments|pos|purchase|purchases|rebate|ref|reference|retail|reversal|savings|scheduled|service|services|shop|statement|store|the|to|transfer|transfers|unpaid|vat|via|with|withdrawal|withdrawals)$'
                  AND length(token) > 1
                ORDER BY ordinality
                LIMIT 2
            ) AS significant
        $$;
        """;

    internal static IRelationalModel RelationalModel(ArgusDbContext context, bool initial)
    {
        IModel model = initial
            ? context.GetService<IModelRuntimeInitializer>().Initialize(new Migrations.InitialBaseline().TargetModel, designTime: true)
            : context.GetService<IDesignTimeModel>().Model;

        return model.GetRelationalModel();
    }

    internal static async Task ValidateBaselineCatalogAsync(ArgusDbContext context, CancellationToken cancellationToken, bool initial = false)
    {
        try
        {
            await ValidateSchemaAsync(context, cancellationToken, initial);
            await IsolationSchemaValidator.ValidateAsync(context, requireRuntimeLogin: false, cancellationToken, initial);
        }
        catch (InvalidOperationException)
        {
            throw new BaselineAdmissionException(BaselineTargetAdmission.SchemaDrift);
        }
    }

    private static async Task ValidateSchemaAsync(ArgusDbContext context, CancellationToken cancellationToken, bool initial)
    {
        IRelationalModel model = RelationalModel(context, initial);
        Catalog catalog = await ReadCatalogAsync(context, cancellationToken);
        ExpectedSchema expected = BuildExpected(model, catalog.Schema);

        foreach (string table in catalog.Tables)
        {
            if (!expected.Tables.Contains(table))
            {
                throw new InvalidOperationException($"schema drift: unexpected table '{table}'");
            }
        }
        foreach (string table in expected.Tables)
        {
            if (!catalog.Tables.Contains(table))
            {
                throw new InvalidOperationException($"schema drift: expected table '{table}' is missing");
            }
        }

        foreach (ExpectedColumn column in expected.Columns)
        {
            CatalogColumn? actual = catalog.Columns.FirstOrDefault(item =>
                string.Equals(item.Table, column.Table, StringComparison.Ordinal) &&
                string.Equals(item.Column, column.Column, StringComparison.Ordinal));
            if (actual is null)
            {
                throw new InvalidOperationException($"schema drift: column '{column.Table}.{column.Column}' is missing");
            }

            ValidateColumn(column, actual);
        }
        foreach (CatalogColumn actual in catalog.Columns)
        {
            if (!expected.Columns.Any(column =>
                    string.Equals(column.Table, actual.Table, StringComparison.Ordinal) &&
                    string.Equals(column.Column, actual.Column, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"schema drift: unexpected column '{actual.Table}.{actual.Column}'");
            }
        }

        foreach (ExpectedIndex index in expected.Indexes)
        {
            CatalogIndex? actual = catalog.Indexes.FirstOrDefault(item => string.Equals(item.Name, index.Name, StringComparison.Ordinal));
            if (actual is null)
            {
                throw new InvalidOperationException($"schema drift: index '{index.Name}' is missing");
            }

            ValidateIndex(index, actual);
        }
        foreach (CatalogIndex actual in catalog.Indexes)
        {
            if (!expected.Indexes.Any(index => string.Equals(index.Name, actual.Name, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"schema drift: unexpected index '{actual.Name}'");
            }
        }

        foreach (ExpectedCheck check in expected.Checks)
        {
            CatalogCheck? actual = catalog.Checks.FirstOrDefault(item => string.Equals(item.Name, check.Name, StringComparison.Ordinal));
            if (actual is null)
            {
                throw new InvalidOperationException($"schema drift: check constraint '{check.Name}' is missing");
            }
            if (!string.Equals(actual.Table, check.Table, StringComparison.Ordinal) ||
                !string.Equals(NormalizeExpression(actual.Sql), check.NormalizedSql, StringComparison.Ordinal) ||
                !actual.IsValidated)
            {
                throw new InvalidOperationException(
                    $"schema drift: check constraint '{check.Name}' definition changed " +
                    $"(actual {NormalizeExpression(actual.Sql)}, expected {check.NormalizedSql}, validated {actual.IsValidated})");
            }
        }
        foreach (CatalogCheck actual in catalog.Checks)
        {
            if (!expected.Checks.Any(check => string.Equals(check.Name, actual.Name, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"schema drift: unexpected check constraint '{actual.Name}'");
            }
        }

        foreach (ExpectedForeignKey foreignKey in expected.ForeignKeys)
        {
            CatalogForeignKey? actual = catalog.ForeignKeys.FirstOrDefault(item => string.Equals(item.Name, foreignKey.Name, StringComparison.Ordinal));
            if (actual is null)
            {
                throw new InvalidOperationException($"schema drift: foreign key '{foreignKey.Name}' is missing");
            }
            if (!string.Equals(actual.Table, foreignKey.Table, StringComparison.Ordinal) ||
                !string.Equals(actual.Columns, string.Join(',', foreignKey.Columns), StringComparison.Ordinal) ||
                !string.Equals(actual.PrincipalSchema, foreignKey.PrincipalSchema, StringComparison.Ordinal) ||
                !string.Equals(actual.PrincipalTable, foreignKey.PrincipalTable, StringComparison.Ordinal) ||
                !string.Equals(actual.PrincipalColumns, string.Join(',', foreignKey.PrincipalColumns), StringComparison.Ordinal) ||
                !string.Equals(actual.OnDelete, foreignKey.OnDelete, StringComparison.Ordinal) ||
                !string.Equals(actual.OnUpdate, foreignKey.OnUpdate, StringComparison.Ordinal) ||
                actual.IsDeferrable ||
                actual.IsDeferred ||
                !actual.IsValidated)
            {
                throw new InvalidOperationException($"schema drift: foreign key '{foreignKey.Name}' definition changed");
            }
        }
        foreach (CatalogForeignKey actual in catalog.ForeignKeys)
        {
            if (!expected.ForeignKeys.Any(foreignKey => string.Equals(foreignKey.Name, actual.Name, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"schema drift: unexpected foreign key '{actual.Name}'");
            }
        }

        foreach (ExpectedUniqueConstraint unique in expected.UniqueConstraints)
        {
            CatalogUniqueConstraint? actual = catalog.UniqueConstraints.FirstOrDefault(item => string.Equals(item.Name, unique.Name, StringComparison.Ordinal));
            if (actual is null)
            {
                throw new InvalidOperationException($"schema drift: unique constraint '{unique.Name}' is missing");
            }
            if (!string.Equals(actual.Table, unique.Table, StringComparison.Ordinal) ||
                !string.Equals(actual.Kind, unique.Kind, StringComparison.Ordinal) ||
                !string.Equals(actual.Columns, string.Join(',', unique.Columns), StringComparison.Ordinal) ||
                !actual.IsValidated)
            {
                throw new InvalidOperationException(
                    $"schema drift: unique constraint '{unique.Name}' definition changed " +
                    $"(actual {actual.Table}/{actual.Kind}/{actual.Columns}, expected {unique.Table}/{unique.Kind}/{string.Join(',', unique.Columns)})");
            }
        }
        foreach (CatalogUniqueConstraint actual in catalog.UniqueConstraints)
        {
            if (!expected.UniqueConstraints.Any(unique => string.Equals(unique.Name, actual.Name, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"schema drift: unexpected unique constraint '{actual.Name}'");
            }
        }

        if (string.IsNullOrWhiteSpace(catalog.MerchantKeyFunction) ||
            !string.Equals(NormalizeFunction(catalog.MerchantKeyFunction), NormalizeFunction(FilteredMerchantKeyFunctionDefinition), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("schema drift: argus_merchant_key function is missing or its definition changed");
        }
    }

    private static ExpectedSchema BuildExpected(IRelationalModel model, string schema)
    {
        HashSet<string> tables = new(StringComparer.Ordinal) { "__EFMigrationsHistory" };
        List<ExpectedColumn> columns = [];
        List<ExpectedIndex> indexes = [];
        List<ExpectedCheck> checks = [];
        List<ExpectedForeignKey> foreignKeys = [];
        List<ExpectedUniqueConstraint> uniqueConstraints = [];

        foreach (ITable table in model.Tables)
        {
            tables.Add(table.Name);
            columns.AddRange(table.Columns.Select(column => new ExpectedColumn(
                table.Name, column.Name, NormalizeType(column.StoreType), column.IsNullable, ExpectedDefault(column),
                NormalizeExpression(column.ComputedColumnSql), column.IsStored == true)));
            indexes.AddRange(table.Indexes.Select(index => new ExpectedIndex(
                index.Name!, table.Name, index.Columns.Select(column => column.Name).ToArray(), index.IsUnique,
                NormalizeExpression(index.Filter), Descending(index))));
            checks.AddRange(table.CheckConstraints.Select(check => new ExpectedCheck(
                check.Name!, table.Name, NormalizeExpression(check.Sql) ?? string.Empty)));
            foreignKeys.AddRange(table.ForeignKeyConstraints.Select(foreignKey => new ExpectedForeignKey(
                foreignKey.Name!, table.Name, foreignKey.Columns.Select(column => column.Name).ToArray(), schema,
                foreignKey.PrincipalTable.Name, foreignKey.PrincipalColumns.Select(column => column.Name).ToArray(),
                ReferentialActionCode(foreignKey.OnDeleteAction), "a")));
            uniqueConstraints.AddRange(table.UniqueConstraints.Select(unique => new ExpectedUniqueConstraint(
                unique.Name!, table.Name, ReferenceEquals(unique, table.PrimaryKey) ? "p" : "u",
                unique.Columns.Select(column => column.Name).ToArray())));
        }

        return new ExpectedSchema(tables, columns, indexes, checks, foreignKeys, uniqueConstraints);
    }

    private static void ValidateColumn(ExpectedColumn expected, CatalogColumn actual)
    {
        if (!string.Equals(NormalizeType(actual.StoreType), expected.StoreType, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"schema drift: column '{expected.Table}.{expected.Column}' has type '{actual.StoreType}', expected '{expected.StoreType}'");
        }
        if (actual.IsNullable != expected.IsNullable)
        {
            throw new InvalidOperationException($"schema drift: column '{expected.Table}.{expected.Column}' nullability differs");
        }
        if (!string.Equals(NormalizeDefault(actual.DefaultSql), expected.DefaultSql, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"schema drift: column '{expected.Table}.{expected.Column}' default changed");
        }
        if (actual.IsGenerated != expected.IsGenerated)
        {
            throw new InvalidOperationException($"schema drift: column '{expected.Table}.{expected.Column}' generated status changed");
        }
        if (expected.IsGenerated &&
            !string.Equals(NormalizeExpression(actual.GeneratedSql), expected.GeneratedSql, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"schema drift: column '{expected.Table}.{expected.Column}' generated expression changed");
        }
    }

    private static void ValidateIndex(ExpectedIndex expected, CatalogIndex actual)
    {
        if (!string.Equals(actual.Table, expected.Table, StringComparison.Ordinal) ||
            !string.Equals(actual.Columns, string.Join(',', expected.Columns), StringComparison.Ordinal) ||
            actual.IsUnique != expected.IsUnique ||
            !string.Equals(NormalizeExpression(actual.Filter), expected.Filter, StringComparison.Ordinal) ||
            !string.Equals(actual.Descending, expected.Descending, StringComparison.Ordinal) ||
            !actual.IsValid)
        {
            throw new InvalidOperationException($"schema drift: index '{expected.Name}' definition changed");
        }
    }

    private static async Task<Catalog> ReadCatalogAsync(ArgusDbContext context, CancellationToken cancellationToken)
    {
        var tables = (await ReadStringColumnAsync(
            context,
            "SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = current_schema() AND table_type = 'BASE TABLE'",
            cancellationToken)).ToHashSet(StringComparer.Ordinal);

        if (tables.Count == 0)
        {
            return new Catalog(tables, [], [], [], [], [], string.Empty, string.Empty);
        }

        var columns = await context.Database.SqlQueryRaw<CatalogColumn>("""
            SELECT c.relname AS "Table",
                   a.attname AS "Column",
                   format_type(a.atttypid, a.atttypmod) AS "StoreType",
                   NOT a.attnotnull AS "IsNullable",
                   CASE WHEN a.attgenerated = '' THEN pg_get_expr(d.adbin, d.adrelid) END AS "DefaultSql",
                   CASE WHEN a.attgenerated = 's' THEN pg_get_expr(d.adbin, d.adrelid) END AS "GeneratedSql",
                   a.attgenerated = 's' AS "IsGenerated"
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE n.nspname = current_schema()
              AND c.relkind = 'r'
              AND c.relname <> '__EFMigrationsHistory'
              AND a.attnum > 0
              AND NOT a.attisdropped
            ORDER BY c.relname, a.attnum
            """).ToListAsync(cancellationToken);

        var indexes = await context.Database.SqlQueryRaw<CatalogIndex>("""
            SELECT i.relname AS "Name",
                   t.relname AS "Table",
                   (SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                    FROM unnest(ix.indkey) WITH ORDINALITY k(attnum, ord)
                    JOIN pg_attribute a ON a.attrelid = ix.indrelid AND a.attnum = k.attnum) AS "Columns",
                   ix.indisunique AS "IsUnique",
                   pg_get_expr(ix.indpred, ix.indrelid) AS "Filter",
                   (SELECT string_agg(CASE WHEN pg_index_column_has_property(ix.indexrelid, k.ord::int, 'desc') THEN '1' ELSE '0' END, '' ORDER BY k.ord)
                    FROM unnest(ix.indkey) WITH ORDINALITY k(attnum, ord)) AS "Descending",
                   ix.indisvalid AS "IsValid"
            FROM pg_index ix
            JOIN pg_class i ON i.oid = ix.indexrelid
            JOIN pg_class t ON t.oid = ix.indrelid
            JOIN pg_namespace n ON n.oid = t.relnamespace
            WHERE n.nspname = current_schema()
              AND t.relname <> '__EFMigrationsHistory'
              AND NOT EXISTS (
                  SELECT 1 FROM pg_constraint c
                  WHERE c.conindid = ix.indexrelid AND c.contype IN ('p', 'u'))
            ORDER BY i.relname
            """).ToListAsync(cancellationToken);

        var checks = await context.Database.SqlQueryRaw<CatalogCheck>("""
            SELECT c.conname AS "Name",
                   t.relname AS "Table",
                   pg_get_expr(c.conbin, c.conrelid) AS "Sql",
                   c.convalidated AS "IsValidated"
            FROM pg_constraint c
            JOIN pg_class t ON t.oid = c.conrelid
            JOIN pg_namespace n ON n.oid = t.relnamespace
            WHERE n.nspname = current_schema()
              AND t.relname <> '__EFMigrationsHistory'
              AND c.contype = 'c'
            ORDER BY c.conname
            """).ToListAsync(cancellationToken);

        var foreignKeys = await context.Database.SqlQueryRaw<CatalogForeignKey>("""
            SELECT c.conname AS "Name",
                   t.relname AS "Table",
                   (SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                    FROM unnest(c.conkey) WITH ORDINALITY k(attnum, ord)
                    JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = k.attnum) AS "Columns",
                   pn.nspname AS "PrincipalSchema",
                   p.relname AS "PrincipalTable",
                   (SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                    FROM unnest(c.confkey) WITH ORDINALITY k(attnum, ord)
                    JOIN pg_attribute a ON a.attrelid = c.confrelid AND a.attnum = k.attnum) AS "PrincipalColumns",
                   c.confdeltype::text AS "OnDelete",
                   c.confupdtype::text AS "OnUpdate",
                   c.condeferrable AS "IsDeferrable",
                   c.condeferred AS "IsDeferred",
                   c.convalidated AS "IsValidated"
            FROM pg_constraint c
            JOIN pg_class t ON t.oid = c.conrelid
            JOIN pg_class p ON p.oid = c.confrelid
            JOIN pg_namespace pn ON pn.oid = p.relnamespace
            JOIN pg_namespace n ON n.oid = t.relnamespace
            WHERE n.nspname = current_schema()
              AND t.relname <> '__EFMigrationsHistory'
              AND c.contype = 'f'
            ORDER BY c.conname
            """).ToListAsync(cancellationToken);

        var uniqueConstraints = await context.Database.SqlQueryRaw<CatalogUniqueConstraint>("""
            SELECT c.conname AS "Name",
                   t.relname AS "Table",
                   c.contype::text AS "Kind",
                   (SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                    FROM unnest(c.conkey) WITH ORDINALITY k(attnum, ord)
                    JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = k.attnum) AS "Columns",
                   c.convalidated AS "IsValidated"
            FROM pg_constraint c
            JOIN pg_class t ON t.oid = c.conrelid
            JOIN pg_namespace n ON n.oid = t.relnamespace
            WHERE n.nspname = current_schema()
              AND t.relname <> '__EFMigrationsHistory'
              AND c.contype IN ('p', 'u')
            ORDER BY c.conname
            """).ToListAsync(cancellationToken);

        List<string> functionDefinitions = await ReadStringColumnAsync(
            context,
            "SELECT pg_get_functiondef(p.oid) AS \"Value\" FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = current_schema() AND p.proname = 'argus_merchant_key'",
            cancellationToken);
        List<string> schemas = await ReadStringColumnAsync(context, "SELECT current_schema() AS \"Value\"", cancellationToken);

        return new Catalog(
            tables,
            columns,
            indexes,
            checks,
            foreignKeys,
            uniqueConstraints,
            functionDefinitions.FirstOrDefault() ?? string.Empty,
            schemas.FirstOrDefault() ?? string.Empty);
    }

    private static string NormalizeType(string value) =>
        value.Replace("timestamp with time zone", "timestamptz", StringComparison.OrdinalIgnoreCase)
             .Replace(" ", string.Empty, StringComparison.Ordinal)
             .ToLowerInvariant();

    private static string? ExpectedDefault(IColumn column)
    {
        if (column.DefaultValueSql is not null)
        {
            return NormalizeDefault(column.DefaultValueSql);
        }
        if (column.DefaultValue is null)
        {
            return null;
        }

        return column.DefaultValue switch
        {
            bool boolean => boolean ? "true" : "false",
            int integer => integer.ToString(CultureInfo.InvariantCulture),
            long longValue => longValue.ToString(CultureInfo.InvariantCulture),
            string text => NormalizeDefault($"'{text}'"),
            _ => NormalizeDefault(Convert.ToString(column.DefaultValue, CultureInfo.InvariantCulture) ?? string.Empty),
        };
    }

    private static string? NormalizeDefault(string? value)
    {
        if (value is null)
        {
            return null;
        }

        return NormalizeSqlTokens(value, removeCreateKeywords: false, removeFunctionDelimiters: false);
    }

    private static string? NormalizeExpression(string? value)
    {
        if (value is null)
        {
            return null;
        }

        return NormalizeSqlTokens(value, removeCreateKeywords: false, removeFunctionDelimiters: false);
    }

    private static string NormalizeFunction(string value) =>
        NormalizeSqlTokens(value, removeCreateKeywords: true, removeFunctionDelimiters: true);

    private static string NormalizeSqlTokens(string value,
                                             bool removeCreateKeywords,
                                             bool removeFunctionDelimiters)
    {
        string normalized = MaskQuotedText(value, out Dictionary<string, string> quotedText, out HashSet<string> stringLiterals);
        if (removeCreateKeywords)
        {
            normalized = Regex.Replace(normalized, @"[a-zA-Z_][a-zA-Z0-9_]*\.argus_merchant_key", "argus_merchant_key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            normalized = normalized.Replace("$function$", "$$", StringComparison.Ordinal);
        }
        else
        {
            // Canonicalize the ANY(ARRAY[...]) form PostgreSQL uses for IN lists.
            // Function bodies are compared as stored and are not rewritten.
            normalized = Regex.Replace(normalized, @"=\s*ANY\s*\(\s*ARRAY\s*\[", "IN (", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            normalized = Regex.Replace(normalized, @"\]\s*\)", ")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        List<string> tokens = TokenizeSql(normalized);
        if (!removeCreateKeywords)
        {
            tokens = RemoveRedundantLiteralCasts(tokens, stringLiterals);
        }

        var result = new List<string>();
        bool inFunctionHeader = removeCreateKeywords;
        foreach (string token in tokens)
        {
            if (token.StartsWith('\u0001'))
            {
                result.Add(token);
                continue;
            }

            if (token.StartsWith('\''))
            {
                result.Add(token);
                continue;
            }

            string lower = token.ToLowerInvariant();
            if (lower is "$$" or ";")
            {
                continue;
            }

            if (inFunctionHeader)
            {
                if (lower is "create" or "or" or "replace")
                {
                    continue;
                }

                inFunctionHeader = false;
            }

            result.Add(lower);
        }

        if (!removeCreateKeywords)
        {
            RemoveRedundantParentheses(result);
        }

        for (int index = 0; index < result.Count; index++)
        {
            if (quotedText.TryGetValue(result[index], out string? literal))
            {
                result[index] = literal;
            }
        }

        return string.Join(' ', result);
    }

    private static List<string> RemoveRedundantLiteralCasts(List<string> tokens,
                                                            HashSet<string> stringLiterals)
    {
        var result = new List<string>(tokens.Count);
        for (int index = 0; index < tokens.Count; index++)
        {
            string token = tokens[index];
            bool stringLiteral = result.Count > 0 && stringLiterals.Contains(result[^1]);
            bool numericLiteral = result.Count > 0 &&
                (IsNumericLiteral(result[^1]) ||
                 (result.Count >= 3 && result[^1] == ")" && result[^3] == "(" && IsNumericLiteral(result[^2])));
            if (!string.Equals(token, "::", StringComparison.Ordinal) || (!stringLiteral && !numericLiteral))
            {
                result.Add(token);
                continue;
            }

            int typeIndex = index + 1;
            if (typeIndex >= tokens.Count)
            {
                result.Add(token);
                continue;
            }

            string type = tokens[typeIndex].ToLowerInvariant();
            int typeTokens;
            if (type == "text" && stringLiteral)
            {
                typeTokens = 1;
            }
            else if (type == "numeric" && numericLiteral)
            {
                typeTokens = 1;
            }
            else if (type == "character" &&
                     typeIndex + 1 < tokens.Count &&
                     string.Equals(tokens[typeIndex + 1], "varying", StringComparison.OrdinalIgnoreCase))
            {
                typeTokens = 2;
            }
            else
            {
                result.Add(token);
                continue;
            }

            int afterType = typeIndex + typeTokens;
            if (afterType < tokens.Count && tokens[afterType] is "(" or "[" or "::")
            {
                // A type modifier, array suffix, or further cast means the
                // conversion is not a display-only cast on the literal.
                result.Add(token);
                continue;
            }

            index = afterType - 1;
        }

        return result;
    }

    /// <summary>
    /// A bare numeric literal, optionally signed or decimal. PostgreSQL adds a
    /// display-only <c>::numeric</c> cast to such literals in numeric check
    /// constraints; removing it keeps the semantic comparison stable.
    /// </summary>
    private static bool IsNumericLiteral(string token) =>
        token.Length > 0 &&
        (char.IsAsciiDigit(token[0]) || token[0] is '-' or '+') &&
        token.All(character => char.IsAsciiDigit(character) || character is '.' or '-' or '+');

    private static string MaskQuotedText(string value,
                                         out Dictionary<string, string> quotedText,
                                         out HashSet<string> stringLiterals)
    {
        quotedText = new Dictionary<string, string>(StringComparer.Ordinal);
        stringLiterals = new HashSet<string>(StringComparer.Ordinal);
        var builder = new StringBuilder(value.Length);
        int index = 0;
        int quotedIndex = 0;
        while (index < value.Length)
        {
            char character = value[index];
            if (character is not '\'' and not '"')
            {
                builder.Append(character);
                index++;
                continue;
            }

            int start = index;
            char quote = character;
            index++;
            while (index < value.Length)
            {
                if (value[index] != quote)
                {
                    index++;
                    continue;
                }

                if (index + 1 < value.Length && value[index + 1] == quote)
                {
                    index += 2;
                    continue;
                }

                index++;
                break;
            }

            string placeholder = $"\u0001argus_quoted_{Guid.NewGuid():N}_{quotedIndex}\u0001";
            quotedIndex++;
            quotedText.Add(placeholder, value[start..index]);
            if (quote == '\'')
            {
                stringLiterals.Add(placeholder);
            }
            builder.Append(' ');
            builder.Append(placeholder);
            builder.Append(' ');
        }

        return builder.ToString();
    }

    private static List<string> TokenizeSql(string value)
    {
        var tokens = new List<string>();
        int index = 0;
        while (index < value.Length)
        {
            char character = value[index];
            if (char.IsWhiteSpace(character))
            {
                index++;
                continue;
            }

            if (character == ':' && index + 1 < value.Length && value[index + 1] == ':')
            {
                tokens.Add("::");
                index += 2;
                continue;
            }

            if (character == '\'')
            {
                int start = index;
                index++;
                while (index < value.Length)
                {
                    if (value[index] == '\'')
                    {
                        if (index + 1 < value.Length && value[index + 1] == '\'')
                        {
                            index += 2;
                            continue;
                        }

                        index++;
                        break;
                    }

                    index++;
                }

                tokens.Add(value[start..index]);
                continue;
            }

            if (character is '(' or ')' or ',' or '[' or ']' or ';')
            {
                tokens.Add(character.ToString());
                index++;
                continue;
            }

            int tokenStart = index;
            while (index < value.Length &&
                   !char.IsWhiteSpace(value[index]) &&
                   value[index] is not '(' and not ')' and not ',' and not '[' and not ']' and not ';' and not '\'' &&
                   !(value[index] == ':' && index + 1 < value.Length && value[index + 1] == ':'))
            {
                index++;
            }

            tokens.Add(value[tokenStart..index]);
        }

        return tokens;
    }

    private static void RemoveRedundantParentheses(List<string> tokens)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int index = 0; index < tokens.Count; index++)
            {
                if (!string.Equals(tokens[index], "(", StringComparison.Ordinal))
                {
                    continue;
                }

                int depth = 0;
                int close = -1;
                for (int cursor = index; cursor < tokens.Count; cursor++)
                {
                    if (string.Equals(tokens[cursor], "(", StringComparison.Ordinal))
                    {
                        depth++;
                    }
                    else if (string.Equals(tokens[cursor], ")", StringComparison.Ordinal))
                    {
                        depth--;
                        if (depth == 0)
                        {
                            close = cursor;
                            break;
                        }
                    }
                }

                if (close == -1)
                {
                    continue;
                }

                if (index == 0 && close == tokens.Count - 1)
                {
                    tokens.RemoveAt(close);
                    tokens.RemoveAt(index);
                    changed = true;
                    break;
                }

                bool hasNested = false;
                bool hasBoolean = false;
                for (int cursor = index + 1; cursor < close; cursor++)
                {
                    if (string.Equals(tokens[cursor], "(", StringComparison.Ordinal))
                    {
                        hasNested = true;
                        break;
                    }
                    if (tokens[cursor] is "and" or "or")
                    {
                        hasBoolean = true;
                    }
                }

                if (hasNested)
                {
                    continue;
                }

                if (!hasBoolean)
                {
                    tokens.RemoveAt(close);
                    tokens.RemoveAt(index);
                    changed = true;
                    break;
                }
            }
        }
    }

    private static string Descending(ITableIndex index)
    {
        int count = index.Columns.Count;
        if (index.IsDescending is null || index.IsDescending.Count == 0)
        {
            return new string('0', count);
        }

        return string.Concat(index.IsDescending.Select(value => value ? '1' : '0'));
    }

    private static string ReferentialActionCode(Microsoft.EntityFrameworkCore.Migrations.ReferentialAction action) => action switch
    {
        Microsoft.EntityFrameworkCore.Migrations.ReferentialAction.Cascade => "c",
        Microsoft.EntityFrameworkCore.Migrations.ReferentialAction.Restrict => "r",
        Microsoft.EntityFrameworkCore.Migrations.ReferentialAction.SetNull => "n",
        Microsoft.EntityFrameworkCore.Migrations.ReferentialAction.SetDefault => "d",
        _ => "a",
    };

    private static async Task<List<string>> ReadStringColumnAsync(ArgusDbContext context,
                                                                  string sql,
                                                                  CancellationToken cancellationToken,
                                                                  params object[] parameters)
    {
        IQueryable<string> query = parameters.Length == 0
            ? context.Database.SqlQueryRaw<string>(sql)
            : context.Database.SqlQueryRaw<string>(sql, parameters);

        return await query.ToListAsync(cancellationToken);
    }

    private sealed class Catalog
    {
        public Catalog(HashSet<string> tables,
                       List<CatalogColumn> columns,
                       List<CatalogIndex> indexes,
                       List<CatalogCheck> checks,
                       List<CatalogForeignKey> foreignKeys,
                       List<CatalogUniqueConstraint> uniqueConstraints,
                       string merchantKeyFunction,
                       string schema)
        {
            Tables = tables;
            Columns = columns;
            Indexes = indexes;
            Checks = checks;
            ForeignKeys = foreignKeys;
            UniqueConstraints = uniqueConstraints;
            MerchantKeyFunction = merchantKeyFunction;
            Schema = schema;
        }

        public HashSet<string> Tables { get; }
        public List<CatalogColumn> Columns { get; }
        public List<CatalogIndex> Indexes { get; }
        public List<CatalogCheck> Checks { get; }
        public List<CatalogForeignKey> ForeignKeys { get; }
        public List<CatalogUniqueConstraint> UniqueConstraints { get; }
        public string MerchantKeyFunction { get; }
        public string Schema { get; }
    }

    private sealed class CatalogColumn
    {
        public string Table { get; set; } = string.Empty;
        public string Column { get; set; } = string.Empty;
        public string StoreType { get; set; } = string.Empty;
        public bool IsNullable { get; set; }
        public string? DefaultSql { get; set; }
        public string? GeneratedSql { get; set; }
        public bool IsGenerated { get; set; }
    }

    private sealed class CatalogIndex
    {
        public string Name { get; set; } = string.Empty;
        public string Table { get; set; } = string.Empty;
        public string Columns { get; set; } = string.Empty;
        public bool IsUnique { get; set; }
        public string? Filter { get; set; }
        public string Descending { get; set; } = string.Empty;
        public bool IsValid { get; set; }
    }

    private sealed class CatalogCheck
    {
        public string Name { get; set; } = string.Empty;
        public string Table { get; set; } = string.Empty;
        public string Sql { get; set; } = string.Empty;
        public bool IsValidated { get; set; }
    }

    private sealed class CatalogForeignKey
    {
        public string Name { get; set; } = string.Empty;
        public string Table { get; set; } = string.Empty;
        public string Columns { get; set; } = string.Empty;
        public string PrincipalSchema { get; set; } = string.Empty;
        public string PrincipalTable { get; set; } = string.Empty;
        public string PrincipalColumns { get; set; } = string.Empty;
        public string OnDelete { get; set; } = string.Empty;
        public string OnUpdate { get; set; } = string.Empty;
        public bool IsDeferrable { get; set; }
        public bool IsDeferred { get; set; }
        public bool IsValidated { get; set; }
    }

    private sealed class CatalogUniqueConstraint
    {
        public string Name { get; set; } = string.Empty;
        public string Table { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Columns { get; set; } = string.Empty;
        public bool IsValidated { get; set; }
    }

    private sealed record ExpectedSchema(
        HashSet<string> Tables,
        List<ExpectedColumn> Columns,
        List<ExpectedIndex> Indexes,
        List<ExpectedCheck> Checks,
        List<ExpectedForeignKey> ForeignKeys,
        List<ExpectedUniqueConstraint> UniqueConstraints);

    private sealed record ExpectedColumn(
        string Table,
        string Column,
        string StoreType,
        bool IsNullable,
        string? DefaultSql,
        string? GeneratedSql,
        bool IsGenerated);

    private sealed record ExpectedIndex(
        string Name,
        string Table,
        IReadOnlyList<string> Columns,
        bool IsUnique,
        string? Filter,
        string Descending);

    private sealed record ExpectedCheck(string Name, string Table, string NormalizedSql);

    private sealed record ExpectedForeignKey(
        string Name,
        string Table,
        IReadOnlyList<string> Columns,
        string PrincipalSchema,
        string PrincipalTable,
        IReadOnlyList<string> PrincipalColumns,
        string OnDelete,
        string OnUpdate);

    private sealed record ExpectedUniqueConstraint(
        string Name,
        string Table,
        string Kind,
        IReadOnlyList<string> Columns);
}
