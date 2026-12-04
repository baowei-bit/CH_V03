using System.Text;
using CH_V03.Core.ResultExport;

namespace CH_V03.Export.JiaLianYi;

public sealed class JiaLianYiExportPlugin : IResultExportPlugin
{
    public string Id => "JiaLianYi.Export";

    public string Name => "嘉联益 CSV/DCL 导出";

    public IReadOnlyList<ExportPluginConfigField> GetConfigFields()
    {
        return new[]
        {
            Field("CsvDirectory", "CSV目录"),
            new ExportPluginConfigField { Key = SpecialTestValue.OptionKey, DisplayName = "特殊项测试值隐藏", DefaultValue = "false", IsCheckbox = true },
            Field("FailCsvDirectory", "FAIL CSV目录"),
            Field("DclDirectory", "DCL目录"),
            Field("CsvName", "CSV文件前缀"),
            Field("PartNumber", "产品料号"),
            Field("Station", "测试站别"),
            Field("ModifyUser", "测试人员"),
            Field("Mechine", "设备"),
            Field("Tooling", "治具"),
            Field("JobNo", "工单"),
            Field("OperationSeq", "制程序号"),
            Field("ItemCode", "品号"),
            Field("Unit", "单位", "pcs"),
            Field("Module", "模块", "1"),
            Field("SwVersion", "软件版本"),
            Field("DclEnabled", "生成DCL", "true"),
            Field("LegacyDirectoryLayout", "旧版分目录", "false"),
            Field("UseLegacyDclFormat", "旧版DCL格式", "false"),
            Field("DclExtension", "DCL扩展名", ".txt")
        };
    }

    public async Task<ResultExportResult> ExportAsync(ResultExportContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var csvPath = await ExportCsvAsync(context, cancellationToken);
            var dclPath = string.Empty;
            if (IsEnabled(context.GetOption("DclEnabled", "true")) && !string.IsNullOrWhiteSpace(context.Snapshot.Barcode))
            {
                dclPath = await ExportDclAsync(context, cancellationToken);
            }

            var files = string.IsNullOrWhiteSpace(dclPath) ? csvPath : $"{csvPath}; {dclPath}";
            return ResultExportResult.Success(Name, "嘉联益导出完成", files);
        }
        catch (Exception ex)
        {
            return ResultExportResult.Fail(Name, $"嘉联益导出失败：{ex.Message}");
        }
    }

    private static async Task<string> ExportCsvAsync(ResultExportContext context, CancellationToken cancellationToken)
    {
        var directory = GetResultDirectory(context, "CSV");
        Directory.CreateDirectory(directory);

        var exportDate = context.Snapshot.EndTime ?? DateTime.Now;
        var itemCode = MakeValidFileName(context.GetOption("ItemCode"));
        if (string.IsNullOrWhiteSpace(itemCode))
        {
            itemCode = MakeValidFileName(context.Snapshot.Barcode);
        }

        if (string.IsNullOrWhiteSpace(itemCode))
        {
            itemCode = MakeValidFileName(context.GetOption("CsvName", context.Configuration.Output.CsvName));
        }

        var fileName = $"{itemCode}_{exportDate:yyyyMMdd}.csv";
        var filePath = Path.Combine(directory, ResultExportFileName.ApplyTestPieceSuffix(context, fileName));
        string[] headerRows =
        [
            BuildHeader(context),
            BuildHighPointLine(context),
            BuildLowPointLine(context),
            BuildLowerLimitLine(context),
            BuildUpperLimitLine(context),
            BuildUnitLine(context)
        ];
        filePath = CsvSummaryFile.ResolvePath(filePath, headerRows);
        var exists = File.Exists(filePath);

        await using var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        await using var writer = new StreamWriter(stream, Encoding.UTF8);

        if (!exists)
        {
            foreach (var row in headerRows)
            {
                await writer.WriteLineAsync(row.AsMemory(), cancellationToken);
            }
        }

        await writer.WriteLineAsync(BuildResultLine(context));
        return filePath;
    }

    private static async Task<string> ExportDclAsync(ResultExportContext context, CancellationToken cancellationToken)
    {
        var directory = GetResultDirectory(context, "DCL");
        Directory.CreateDirectory(directory);
        var extension = context.GetOption("DclExtension", ".txt");
        if (!extension.StartsWith('.'))
        {
            extension = "." + extension;
        }

        var fileName = context.Configuration.Compatibility.EnableKunshanJiaLianYiDedicatedConfiguration
            && context.Configuration.User.Jly.UseSnTimeForTxtFileName && string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase)
            ? $"{MakeValidFileName(context.Snapshot.Barcode)}_{DateTime.Now:yyMMddHHmmss}"
            : MakeValidFileName(context.Snapshot.Barcode);
        var filePath = Path.Combine(directory, ResultExportFileName.ApplyTestPieceSuffix(context, fileName + extension));
        var content = IsEnabled(context.GetOption("UseLegacyDclFormat"))
            ? BuildLegacyDcl(context)
            : BuildDcl(context);
        await File.WriteAllTextAsync(filePath, content, Encoding.Default, cancellationToken);
        return filePath;
    }

    private static string GetResultDirectory(ResultExportContext context, string childDirectory)
    {
        var passDirectory = context.GetOption("CsvDirectory", context.Configuration.Output.CsvDirectory);
        var failDirectory = context.GetOption("FailCsvDirectory", passDirectory);
        var baseDirectory = context.Snapshot.IsPass == true ? passDirectory : failDirectory;

        if (!IsEnabled(context.GetOption("LegacyDirectoryLayout")))
        {
            return childDirectory == "DCL"
                ? context.GetOption("DclDirectory", context.Configuration.Output.DclDirectory)
                : baseDirectory;
        }

        var flag = "_";
        var barcode = context.Snapshot.Barcode ?? string.Empty;
        if (barcode.Length >= 9)
        {
            flag = MakeValidFileName(barcode[8].ToString());
        }

        return Path.Combine(baseDirectory, flag, childDirectory);
    }

    private static string BuildHeader(ResultExportContext context)
    {
        var fixedHeaders = new[]
        {
            "SerialNumber", "Test Pass/Fail Status", "errCode", "PartNumber", "Station", "ModifyUser", "Mechine", "Tooling",
            "JobNo", "OperationSeq", "ltemCode", "Unit", "Module", "StartTime", "EndTime", "TestTime", "Failing items",
            "errValue", "swversion", "attribute1"
        };

        return Join(fixedHeaders.Concat(context.Snapshot.Items.Select(item => item.ItemName)));
    }

    private static string BuildLowerLimitLine(ResultExportContext context)
    {
        return "Lower Limit----->," + Blank(19) + Join(context.Snapshot.Items.Select(item => item.LowerLimit));
    }

    private static string BuildUpperLimitLine(ResultExportContext context)
    {
        return "Upper Limit----->," + Blank(19) + Join(context.Snapshot.Items.Select(item => item.UpperLimit));
    }

    private static string BuildUnitLine(ResultExportContext context)
    {
        return "Measurement Unit----->," + Blank(19) + Join(context.Snapshot.Items.Select(item => item.Unit));
    }

    private static string BuildHighPointLine(ResultExportContext context)
    {
        return "high_point----->," + Blank(19) + Join(context.Snapshot.Items.Select(item => item.PointA));
    }

    private static string BuildLowPointLine(ResultExportContext context)
    {
        return "low_point----->," + Blank(19) + Join(context.Snapshot.Items.Select(item => item.PointB));
    }

    private static string BuildResultLine(ResultExportContext context)
    {
        var values = new List<string>
        {
            context.Snapshot.Barcode,
            context.ResultText,
            context.FirstFailItem,
            context.GetOption("PartNumber"),
            context.GetOption("Station", context.Configuration.Identity.StationNo),
            context.GetOption("ModifyUser", context.Configuration.Mes.UserNo),
            context.GetOption("Mechine", context.Configuration.Identity.MachineNo),
            context.GetOption("Tooling", context.Configuration.Mes.Tooling),
            context.GetOption("JobNo", context.Configuration.Mes.ProdNo),
            context.GetOption("OperationSeq"),
            context.GetOption("ItemCode"),
            context.GetOption("Unit", "pcs"),
            context.GetOption("Module", "1"),
            context.StartTime.ToString("yyyy/MM/dd HH:mm:ss"),
            context.EndTime.ToString("yyyy/MM/dd HH:mm:ss"),
            context.TestSeconds.ToString("F2"),
            string.Join(';', context.Snapshot.Items.Where(item => !item.IsPass).Select(item => item.ItemName)),
            string.Join(';', context.Snapshot.Items.Where(item => !item.IsPass).Select(item => SpecialTestValue.CsvValue(context, item))),
            context.GetOption("SwVersion", context.Configuration.Identity.TestProgram),
            context.Guid
        };

        values.AddRange(context.Snapshot.Items.Select(item => SpecialTestValue.CsvValue(context, item)));
        return Join(values);
    }

    private static string BuildDcl(ResultExportContext context)
    {
        var builder = new StringBuilder();
        builder.Append($"{DateTime.Now:yyyy/MM/dd HH:mm:ss},");
        builder.Append(",,,,");
        builder.Append($"{context.Snapshot.Barcode},");
        builder.Append($"Product part number:{context.GetOption("PartNumber")},");
        builder.Append($"JobNo:{context.GetOption("JobNo", context.Configuration.Mes.ProdNo)},");
        builder.Append($"Machine:{context.GetOption("Mechine", context.Configuration.Identity.MachineNo)},");
        builder.Append($"Fixture:{context.GetOption("Tooling", context.Configuration.Mes.Tooling)},");
        builder.Append($"OPID:{context.GetOption("ModifyUser", context.Configuration.Mes.UserNo)},");
        builder.Append($"stationNo:{context.GetOption("Station", context.Configuration.Identity.StationNo)},");

        foreach (var item in context.Snapshot.Items)
        {
            var point = string.IsNullOrWhiteSpace(item.PointA) && string.IsNullOrWhiteSpace(item.PointB)
                ? string.Empty
                : $"({item.PointA}-{item.PointB})";
            var spec = string.IsNullOrWhiteSpace(item.LowerLimit) && string.IsNullOrWhiteSpace(item.UpperLimit)
                ? string.Empty
                : $"[{item.LowerLimit},{item.UpperLimit}]";
            builder.Append($" {item.ItemName}{point}{spec}:{item.TestValue}{item.Unit}({(item.IsPass ? "OK" : "NG")});");
        }

        builder.Append($" Test Result: {context.ResultTextNgOk}.");
        return builder.ToString();
    }

    private static string BuildLegacyDcl(ResultExportContext context)
    {
        var builder = new StringBuilder();
        builder.AppendLine("// Header_Data");
        builder.AppendLine("// PASS/FAIL, ICT_ID, SeriesNo, BoardName, BarCode, Date, Time, Result, Retest,WorkSchedule,OperID, DetailResult, MulBrdNum, MulBrdResult,RetryCnt,BeginDate,BeginTime,Version,BoardVersion,FixtureBarcode,PinOffset,LeftRight");
        builder.AppendLine(JoinRaw(new[]
        {
            context.ResultText,
            context.GetOption("Station", context.Configuration.Identity.TestType),
            "1",
            context.Configuration.Identity.ProductName,
            context.Snapshot.Barcode,
            DateTime.Now.ToString("yyyyMMdd"),
            DateTime.Now.ToString("HHmmss"),
            context.Snapshot.IsPass == true ? "P" : "F",
            context.GetOption("Retest", "0"),
            "1",
            context.GetOption("ModifyUser", context.Configuration.Mes.UserNo),
            string.Join(';', context.Snapshot.Items.Where(item => !item.IsPass).Select(item => item.ItemName)),
            "1",
            context.Snapshot.IsPass == true ? "P" : "F",
            "0",
            context.StartTime.ToString("yyyyMMdd"),
            context.StartTime.ToString("HHmmss"),
            context.GetOption("SwVersion", context.Configuration.Identity.TestProgram),
            string.Empty,
            context.GetOption("Tooling", context.Configuration.Mes.Tooling),
            "0",
            string.Empty
        }));
        builder.AppendLine();
        builder.AppendLine("// Component_Data");
        builder.AppendLine("// StepNum, PartName, Act_V, Std_V, Offset, HLim, LLim, Mode, Type, HPin, LPin, Loc, Delay, Msr_V, Dev, Result");

        foreach (var item in context.Snapshot.Items.OrderBy(item => item.Index))
        {
            builder.AppendLine(JoinRaw(new[]
            {
                item.Index.ToString(),
                item.ItemName,
                item.TestValue,
                "NA",
                "NA",
                item.UpperLimit,
                item.LowerLimit,
                string.Empty,
                item.Unit,
                "NA",
                "NA",
                string.Empty,
                "NA",
                "NA",
                "NA",
                "NA"
            }));
        }

        return builder.ToString();
    }

    private static ExportPluginConfigField Field(string key, string displayName, string defaultValue = "")
    {
        return new ExportPluginConfigField
        {
            Key = key,
            DisplayName = displayName,
            DefaultValue = defaultValue,
            IsRequired = false
        };
    }

    private static string Blank(int count)
    {
        return string.Concat(Enumerable.Repeat(",", count));
    }

    private static string Join(IEnumerable<string> values)
    {
        return string.Join(',', values.Select(Escape));
    }

    private static string JoinRaw(IEnumerable<string> values)
    {
        return string.Join(',', values.Select(value => value ?? string.Empty));
    }

    private static string Escape(string? value)
    {
        value ??= string.Empty;
        return value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
    }

    private static string MakeValidFileName(string value)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            value = value.Replace(invalid, '_');
        }

        return value;
    }

    private static bool IsEnabled(string value)
    {
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
    }
}

