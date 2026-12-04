namespace CH_V03.Core.ResultExport;

public static class CsvSummaryFile
{
    public static IEnumerable<string> GroupedPointRows(ResultExportContext context, int fixedColumns, Func<IEnumerable<string>, string> join)
    {
        var items = context.Snapshot.Items;
        if (items.Any(item => item.HasGroupedPoints()))
        {
            var padding = new string(',', fixedColumns);
            yield return "high_point----->" + padding + join(items.Select(item => item.PointA));
            yield return "low_point----->" + padding + join(items.Select(item => item.PointB));
        }
    }

    public static string ResolvePath(string basePath, IReadOnlyList<string> headerRows)
    {
        var directory = Path.GetDirectoryName(basePath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(basePath);
        var extension = Path.GetExtension(basePath);
        for (var suffix = 0; ; suffix++)
        {
            var path = suffix == 0 ? basePath : Path.Combine(directory, $"{name}_v{suffix}{extension}");
            if (!File.Exists(path))
            {
                return path;
            }

            using var reader = File.OpenText(path);
            if (headerRows.All(row => reader.ReadLine() == row))
            {
                return path;
            }
        }
    }
}
