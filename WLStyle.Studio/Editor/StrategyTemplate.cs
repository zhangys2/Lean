namespace WLStyle.Studio.Editor;

/// <summary>
/// The new-strategy template: a self-contained SMA crossover that compiles against the run
/// references, runs on the local SPY sample data, opts in to the symbols and sizer overrides the
/// way StudioSmaCrossWLStyle does ([WLStudioCapabilities] plus the WLStudio helpers), and declares
/// two literal parameters (Fast, Slow). The class name comes from the target file name.
/// </summary>
public static class StrategyTemplate
{
    public const string Namespace = "WorkspaceStrategies";

    public static string Create(string className)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(className);
        if (!StrategySourceEditor.IsValidClassName(className))
        {
            throw new EditorValidationException($"'{className}' is not a valid C# class name.");
        }
        return Template.Replace("__CLASSNAME__", className);
    }

    private const string Template =
        "using System.Collections.Generic;\n" +
        "using QuantConnect;\n" +
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "using QuantConnect.Data;\n" +
        "using QuantConnect.Orders;\n" +
        "\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    /// <summary>\n" +
        "    /// SMA crossover created from the Studio template. Symbols and the position sizer\n" +
        "    /// resolve through the WLStudio helpers, so Studio overrides apply; with no\n" +
        "    /// overrides it trades one share of SPY.\n" +
        "    /// </summary>\n" +
        "    [WLStudioCapabilities(1, \"wl-symbols\", \"wl-sizer\", \"wl-sizer-amount\")]\n" +
        "    public sealed class __CLASSNAME__ : WLStrategyBase\n" +
        "    {\n" +
        "        private readonly Dictionary<Symbol, TimeSeries> _fast = new();\n" +
        "        private readonly Dictionary<Symbol, TimeSeries> _slow = new();\n" +
        "        private Symbol _traded;\n" +
        "        private WLSizeRule _sizeRule;\n" +
        "\n" +
        "        protected override WLStudioCapabilities StudioCapabilities => WLStudioCapabilities.SymbolsAndSizer;\n" +
        "\n" +
        "        public override void Initialize()\n" +
        "        {\n" +
        "            SetStartDate(2013, 10, 7);\n" +
        "            SetEndDate(2013, 10, 11);\n" +
        "            SetCash(100000);\n" +
        "\n" +
        "            _sizeRule = WLSizeRuleOrDefault(new WLSizeRule(WLSizeMode.Quantity, 1m));\n" +
        "\n" +
        "            var seen = new HashSet<Symbol>();\n" +
        "            foreach (var ticker in WLSymbolsOrDefault(\"SPY\"))\n" +
        "            {\n" +
        "                var identity = QuantConnect.Symbol.Create(ticker, SecurityType.Equity, Market.USA);\n" +
        "                if (!seen.Add(identity))\n" +
        "                {\n" +
        "                    continue;\n" +
        "                }\n" +
        "\n" +
        "                var security = AddEquity(ticker, Resolution.Minute);\n" +
        "                _traded ??= security.Symbol;\n" +
        "            }\n" +
        "\n" +
        "            ValidateWLStudioCapabilities();\n" +
        "        }\n" +
        "\n" +
        "        protected override void Initialize(BarHistory bars)\n" +
        "        {\n" +
        "            var fastPeriod = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
        "            var slowPeriod = AddParameter(\"Slow\", 30, 20, 50, 1);\n" +
        "            _fast.Add(bars.Symbol, WLSeries.SMA(bars.Close, fastPeriod));\n" +
        "            _slow.Add(bars.Symbol, WLSeries.SMA(bars.Close, slowPeriod));\n" +
        "        }\n" +
        "\n" +
        "        protected override void Execute(BarHistory bars, int idx)\n" +
        "        {\n" +
        "            if (bars.Symbol != _traded || idx == 0)\n" +
        "            {\n" +
        "                return;\n" +
        "            }\n" +
        "\n" +
        "            var bullish = _fast[bars.Symbol].CrossesOver(_slow[bars.Symbol], idx);\n" +
        "            var bearish = _fast[bars.Symbol].CrossesUnder(_slow[bars.Symbol], idx);\n" +
        "            if (!bullish && !bearish)\n" +
        "            {\n" +
        "                return;\n" +
        "            }\n" +
        "\n" +
        "            if (bearish)\n" +
        "            {\n" +
        "                ClosePosition(bars, \"SMA crossunder\");\n" +
        "                return;\n" +
        "            }\n" +
        "\n" +
        "            if (HasOpenPosition(bars, PositionType.Long))\n" +
        "            {\n" +
        "                return;\n" +
        "            }\n" +
        "\n" +
        "            var basis = (decimal)bars.Close[idx];\n" +
        "            var raw = WLPositionSizing.Calculate(\n" +
        "                _sizeRule,\n" +
        "                new WLSizeContext(\n" +
        "                    WLTradeSide.Long,\n" +
        "                    Portfolio.TotalPortfolioValue,\n" +
        "                    Portfolio.Cash,\n" +
        "                    basis,\n" +
        "                    RiskStop: basis * 0.95m));\n" +
        "            var quantity = WLPositionSizing.Constrain(raw, 1m, null, null, null);\n" +
        "            if (quantity <= 0m)\n" +
        "            {\n" +
        "                return;\n" +
        "            }\n" +
        "\n" +
        "            PlaceTrade(bars, TransactionType.Buy, OrderType.Market, quantity, signalName: \"SMA crossover\");\n" +
        "        }\n" +
        "    }\n" +
        "}\n";
}
