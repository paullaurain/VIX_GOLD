using cAlgo.API;
using cAlgo.API.Internals;
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;


[Robot(TimeZone = "UTC", AccessRights = AccessRights.None)]
public class VIXGoldBot : Robot
{
    // === Volatility Signal Parameters ===
    [Parameter("SP Vol Buy Threshold", DefaultValue = 0.04)]
    public double VixLogretThresholdBuy { get; set; }

    [Parameter("SP Vol Sell Threshold", DefaultValue = -0.04)]
    public double VixLogretThresholdSell { get; set; }

    [Parameter("SP Vol Window (bars)", DefaultValue = 20)]
    public int SpVolWindow { get; set; }

    // === Technical Filters ===
    [Parameter("RSI Window", DefaultValue = 14)]
    public int RsiWindow { get; set; }

    [Parameter("RSI Buy Threshold", DefaultValue = 30)]
    public double RsiBuyThreshold { get; set; }

    [Parameter("RSI Sell Threshold", DefaultValue = 70)]
    public double RsiSellThreshold { get; set; }

    [Parameter("Stats Window (bars)", DefaultValue = 20)]
    public int StatsWindow { get; set; }

    [Parameter("Deviation Multiplier (delta)", DefaultValue = 2.0)]
    public double DeviationMultiplier { get; set; }

    // === Risk Management ===
    [Parameter("Profit Target (%)", DefaultValue = 0.05)]
    public double ProfitTargetPercent { get; set; }

    [Parameter("Loss Limit (%)", DefaultValue = 0.1)]
    public double LossLimitPercent { get; set; }

    [Parameter("Trailing Stop Step (%)", DefaultValue = 0.01)]
    public double TrailingStopStepPercent { get; set; }

    [Parameter("Max Trade Duration (hours)", DefaultValue = 1)]
    public int MaxTradeDurationHours { get; set; }

    [Parameter("Rest Period (bars)", DefaultValue = 4)]
    public int RestPeriodBars { get; set; }

    // === Position Sizing ===
    [Parameter("Capital Usage Ratio", DefaultValue = 0.95)]
    public double CapitalUsageRatio { get; set; }

    [Parameter("Leverage", DefaultValue = 30)]
    public double Leverage { get; set; }

    private Symbol spSymbol;
    private Symbol goldSymbol;
    private Bars spBars;
    private Bars goldBars;

    // Trading state
    private Position activePosition;
    private TradeType lastTradeType;
    private double entryPrice;
    private DateTime entryTime;
    private double previousSpVol;
    private int lastTrailingStep;
    private string actualTradeLogPath;
    private bool tradeLogPathGenerated = false;
    private int barsToWaitBeforeTrade = 0;

    protected override void OnStart()
    {
        // Use current chart symbol for trading
        goldSymbol = Symbol;
        
        // Hardcoded SP500 symbol
        spSymbol = Symbols.GetSymbol("US500");

        if (spSymbol == null)
        {
            Stop();
            Print("Error: US500 symbol not found");
            return;
        }

        // Use current instance's timeframe
        spBars = MarketData.GetBars(TimeFrame, "US500");
        goldBars = Bars;

        Print($"SPVol-Gold Bot Started");
        Print($"Trading Symbol: {goldSymbol.Name}");
        Print($"Timeframe: {TimeFrame}");
        Print($"SP Vol Window: {SpVolWindow} bars");
        Print($"BUY: SP vol Δ > {VixLogretThresholdBuy:F6} AND RSI < {RsiBuyThreshold:F0} AND Price < Mean-{DeviationMultiplier:F1}σ");
        Print($"SELL: SP vol Δ < {VixLogretThresholdSell:F6} AND RSI > {RsiSellThreshold:F0} AND Price > Mean+{DeviationMultiplier:F1}σ");
        Print($"Risk: SL/TP {LossLimitPercent:F2}%, Trailing {TrailingStopStepPercent:F3}%, Max Duration {MaxTradeDurationHours}h");
        Print($"Position: {CapitalUsageRatio:F0}% capital × {Leverage:F0}x leverage");
        Print($"Trading Hours: 15:00-20:00 UTC (30min after SP open, ends 1h15min before close)");

        EnsureTradeLogHeader();
    }

    protected override void OnBar()
    {
        // Generate trade log path on first bar (when Server.Time is properly initialized)
        if (!tradeLogPathGenerated)
        {
            GenerateTradeLogPath();
            EnsureTradeLogHeader();
            tradeLogPathGenerated = true;
        }

        // Increment bars since last trade closed
        if (barsToWaitBeforeTrade > 0)
        {
            barsToWaitBeforeTrade--;
            if (barsToWaitBeforeTrade > 0)
                Print($"Waiting {barsToWaitBeforeTrade} bar(s) before next trade...");
        }

        // Get current bars
        int requiredGoldBars = Math.Max(RsiWindow + 1, StatsWindow);
        if (spBars.Count < SpVolWindow + 1 || goldBars.Count < requiredGoldBars)
            return;

        // Compute SP500 realized volatility (rolling std dev of returns)
        double currentSpVol = CalculateSpRollingVolatility(SpVolWindow);
        if (currentSpVol <= 0 || double.IsNaN(currentSpVol))
            return;
        if (previousSpVol == 0)
        {
            previousSpVol = currentSpVol;
            return; // need a prior vol to compare changes
        }

        // Update previous volatility for next bar
        previousSpVol = currentSpVol;
    }

    protected override void OnTick()
    {
        // Wait for enough data
        int requiredGoldBars = Math.Max(RsiWindow + 1, StatsWindow);
        if (spBars.Count < SpVolWindow + 1 || goldBars.Count < requiredGoldBars)
            return;

        // Wait for previousSpVol to be initialized
        if (previousSpVol == 0)
            return;

        double goldPrice = goldSymbol.Bid;
        DateTime currentTime = Server.Time;

        // Check if we're in trading hours
        if (!IsInTradingHours(currentTime))
        {
            if (activePosition != null)
            {
                Print("Outside trading hours - closing position");
                ClosePosition();
            }
            return;
        }

        // Get current SP volatility
        double currentSpVol = CalculateSpRollingVolatility(SpVolWindow);
        if (currentSpVol <= 0 || double.IsNaN(currentSpVol))
            return;

        // Calculate log change in SP volatility
        double spVolLogret = CalculateLogReturn(currentSpVol, previousSpVol);

        // Check exit conditions if position is open
        if (activePosition != null)
        {
            if (CheckExitConditions(goldPrice, currentTime))
            {
                Print($"EXIT: Closing position at {goldPrice:F2}");
                ClosePosition();
            }
            else
            {
                TryTrailStop(goldPrice);
            }
        }

        // Compute RSI and mean/std for gold
        double rsi = CalculateRsi(RsiWindow);
        CalculateMeanStd(StatsWindow, out double meanPrice, out double stdPrice);
        if (double.IsNaN(rsi) || double.IsNaN(meanPrice) || double.IsNaN(stdPrice) || stdPrice <= 0)
            return;

        double lowerBand = meanPrice - (DeviationMultiplier * stdPrice);
        double upperBand = meanPrice + (DeviationMultiplier * stdPrice);

        // Check entry signals only if no position is open and rest period is complete
        if (activePosition == null && barsToWaitBeforeTrade == 0)
        {
            // BUY signal: SP vol log change > threshold
            if (spVolLogret > VixLogretThresholdBuy && rsi < RsiBuyThreshold && goldPrice < lowerBand)
            {
                Print($"BUY signal generated. SP vol log Δ: {spVolLogret:F6}, RSI: {rsi:F2}, Price<{lowerBand:F2}");
                OpenBuyPosition(goldPrice, currentTime);
            }
            // SELL signal: SP vol log change < threshold
            else if (spVolLogret < VixLogretThresholdSell && rsi > RsiSellThreshold && goldPrice > upperBand)
            {
                Print($"SELL signal generated. SP vol log Δ: {spVolLogret:F6}, RSI: {rsi:F2}, Price>{upperBand:F2}");
                OpenSellPosition(goldPrice, currentTime);
            }
        }
        
    }

    private bool IsInTradingHours(DateTime currentTime)
    {
        TimeSpan timeOfDay = currentTime.TimeOfDay;
        // SP500 opens 14:30 UTC, we start 30min later at 15:00
        // SP500 closes 21:00 UTC, we stop 1h15min earlier at 19:45 (last trades at 20:00 - 15min bar)
        TimeSpan tradingStart = new TimeSpan(15, 0, 0);  // 15:00 UTC
        TimeSpan tradingEnd = new TimeSpan(20, 0, 0);     // 20:00 UTC

        return timeOfDay >= tradingStart && timeOfDay <= tradingEnd;
    }

    private double CalculateLogReturn(double currentPrice, double previousPrice)
    {
        if (previousPrice <= 0)
            return 0.0;

        return Math.Log(currentPrice / previousPrice);
    }

    private double CalculateSpRollingVolatility(int window)
    {
        int count = spBars.Count;
        if (count < window + 1)
            return double.NaN;

        int i = count - 1;
        double sum = 0.0;
        double sumSq = 0.0;
        int n = window;

        for (int k = 0; k < n; k++)
        {
            double p1 = spBars.ClosePrices[i - k];
            double p0 = spBars.ClosePrices[i - k - 1];
            if (p0 <= 0 || p1 <= 0)
                return double.NaN;
            double r = Math.Log(p1 / p0);
            sum += r;
            sumSq += r * r;
        }

        double mean = sum / n;
        double variance = Math.Max(0.0, (sumSq / n) - (mean * mean));
        double stdDev = Math.Sqrt(variance);

        return stdDev;
    }

    private double CalculateRsi(int window)
    {
        int count = goldBars.Count;
        if (count < window + 1)
            return double.NaN;

        int i = count - 1;
        double gain = 0.0;
        double loss = 0.0;
        for (int k = 0; k < window; k++)
        {
            double diff = goldBars.ClosePrices[i - k] - goldBars.ClosePrices[i - k - 1];
            if (diff > 0)
                gain += diff;
            else
                loss += -diff;
        }

        if (loss == 0.0)
            return 100.0;
        if (gain == 0.0)
            return 0.0;

        double avgGain = gain / window;
        double avgLoss = loss / window;
        double rs = avgGain / avgLoss;
        double rsi = 100.0 - (100.0 / (1.0 + rs));
        return rsi;
    }

    private void CalculateMeanStd(int window, out double mean, out double std)
    {
        mean = double.NaN;
        std = double.NaN;
        int count = goldBars.Count;
        if (count < window)
            return;

        int i = count - 1;
        double sum = 0.0;
        double sumSq = 0.0;
        for (int k = 0; k < window; k++)
        {
            double p = goldBars.ClosePrices[i - k];
            sum += p;
            sumSq += p * p;
        }

        mean = sum / window;
        double variance = Math.Max(0.0, (sumSq / window) - (mean * mean));
        std = Math.Sqrt(variance);
    }

    private void EnsureTradeLogHeader()
    {
        try
        {
            if (!File.Exists(actualTradeLogPath))
            {
                File.AppendAllText(actualTradeLogPath,
                    "EntryTime,ExitTime,Side,EntryPrice,ExitPrice,VolumeUnits,Profit,Commission,DurationMinutes" + Environment.NewLine);
                Print($"Created trade log: {actualTradeLogPath}");
            }
        }
        catch (Exception ex)
        {
            Print($"Could not create trade log header: {ex.Message}");
        }
    }

    private void GenerateTradeLogPath()
    {
        DateTime now = DateTime.UtcNow;
        string timestamp = now.ToString("ddMM_HHmm");
        actualTradeLogPath = $"trade_log_{timestamp}.csv";
        Print($"Trade log path: {actualTradeLogPath}");
    }

    private void WriteTradeLog(TradeType side, double entry, double exit, long volumeUnits, DateTime entryTimeUtc, DateTime exitTimeUtc, double profit, double commission)
    {
        try
        {
            double durationMinutes = (exitTimeUtc - entryTimeUtc).TotalMinutes;
            string line = string.Format(CultureInfo.InvariantCulture,
                "{0:u},{1:u},{2},{3:F5},{4:F5},{5},{6:F2},{7:F2},{8:F2}",
                entryTimeUtc, exitTimeUtc, side, entry, exit, volumeUnits, profit, commission, durationMinutes);
            File.AppendAllText(actualTradeLogPath, line + Environment.NewLine);
        }
        catch (Exception ex)
        {
            Print($"Failed to write trade log: {ex.Message}");
        }
    }

    private void TryTrailStop(double currentPrice)
    {
        if (activePosition == null || entryPrice <= 0)
            return;

        double step = TrailingStopStepPercent / 100.0;

        double pctReturn = lastTradeType == TradeType.Buy
            ? (currentPrice - entryPrice) / entryPrice
            : (entryPrice - currentPrice) / entryPrice;

        int stepsReached = (int)Math.Floor(pctReturn / step);
        if (stepsReached <= lastTrailingStep || stepsReached <= 0)
            return;

        Print($"Trailing stop: {stepsReached} steps reached at {step * 100:F2}% each (total {stepsReached * step * 100:F2}%)");

        // Calculate new trailing stop as price (not pips)
        double newStop = lastTradeType == TradeType.Buy
            ? entryPrice * (1.0 + (stepsReached * step) / 2.0)  // Buy: SL moves up
            : entryPrice * (1.0 - (stepsReached * step) / 2.0); // Sell: SL moves down
        
        Print($"Calculated new trailing stop at {newStop:F2}");

        if (activePosition.StopLoss.HasValue)
        {
            double oldStop = activePosition.StopLoss.Value;
            if (lastTradeType == TradeType.Buy && newStop <= oldStop) return;
            if (lastTradeType == TradeType.Sell && newStop >= oldStop) return;
        }

        
        
        Print($"  Before update - SL: {activePosition.StopLoss.Value:F2}, TP: {activePosition.TakeProfit.Value:F2}");
        Print($"  Modifying SL to {newStop:F2}");
        var result = ModifyPosition(activePosition, newStop, activePosition.TakeProfit, ProtectionType.None);
        if (!result.IsSuccessful)
        {
            Print($"ERROR: Failed to modify position - {result.Error}");
            return;
        }

        lastTrailingStep = stepsReached;
        Print($"  After update - SL: {activePosition.StopLoss.Value:F2}, TP: {activePosition.TakeProfit.Value:F2}");
    }

    private long CalculatePositionUnits(double price)
    {
        // Capital allocated = Balance * usage * leverage
        double capitalToInvest = Account.Balance * CapitalUsageRatio * Leverage;
        if (capitalToInvest <= 0 || price <= 0)
            return 0;

        double rawUnits = capitalToInvest / price;
        double normalizedUnits = goldSymbol.NormalizeVolumeInUnits(rawUnits, RoundingMode.Down);

        Print($"Capital to invest: {capitalToInvest:F2}");
        Print($"Volume en lot : {rawUnits:F2}");
        Print($"Volume normalisé : {normalizedUnits:F2}");

        return (long)normalizedUnits;
    }

    private bool CheckExitConditions(double currentGoldPrice, DateTime currentTime)
    {
        if (activePosition == null)
            return false;

        // Calculate return since entry
        double priceReturn = CalculateLogReturn(currentGoldPrice, entryPrice);
        double profitTarget = ProfitTargetPercent / 100.0;
        double lossLimit = -LossLimitPercent / 100.0;

        // Check profit target (0.5%)
        if (lastTradeType == TradeType.Buy && priceReturn >= profitTarget)
        {
            Print($"EXIT: Profit target reached. Return: {priceReturn:F6}");
            return true;
        }

        if (lastTradeType == TradeType.Sell && priceReturn <= lossLimit)
        {
            Print($"EXIT: Profit target reached (short). Return: {priceReturn:F6}");
            return true;
        }

        // Check loss limit (-0.5%)
        if (lastTradeType == TradeType.Buy && priceReturn <= lossLimit)
        {
            Print($"EXIT: Loss limit hit. Return: {priceReturn:F6}");
            return true;
        }

        if (lastTradeType == TradeType.Sell && priceReturn >= profitTarget)
        {
            Print($"EXIT: Loss limit hit (short). Return: {priceReturn:F6}");
            return true;
        }

        // Check max duration (1 hour)
        TimeSpan tradeDuration = currentTime - entryTime;
        if (tradeDuration.TotalHours >= MaxTradeDurationHours)
        {
            Print($"EXIT: Max trade duration exceeded. Duration: {tradeDuration.TotalHours:F2} hours");
            return true;
        }

        return false;
    }

    private void OpenBuyPosition(double price, DateTime time)
    {
        if (activePosition != null)
            return;

        long volume = CalculatePositionUnits(price);
        if (volume <= 0)
        {
            Print("Position size is zero after normalization - skipping BUY");
            return;
        }

        // Compute SL/TP as price levels (not pips)
        double slPrice = price * (1.0 - LossLimitPercent / 100.0);
        double tpPrice = price * (1.0 + ProfitTargetPercent / 100.0);

        TradeResult result = ExecuteMarketOrder(TradeType.Buy, goldSymbol.Name, volume, null, slPrice, tpPrice);
        if (result.IsSuccessful)
        {
            activePosition = result.Position;
            lastTradeType = TradeType.Buy;
            entryPrice = price;
            entryTime = time;
            lastTrailingStep = 0;

            Print($"BUY position opened at {price:F2} at {time:G}");
            Print($"  SL/TP at open - SL: {(activePosition.StopLoss.HasValue ? activePosition.StopLoss.Value.ToString("F2") : "None")}, TP: {(activePosition.TakeProfit.HasValue ? activePosition.TakeProfit.Value.ToString("F2") : "None")}");
        }
        else
        {
            Print($"ERROR: BUY order failed - {result.Error}");
        }
    }

    private void OpenSellPosition(double price, DateTime time)
    {
        if (activePosition != null)
            return;

        long volume = CalculatePositionUnits(price);
        if (volume <= 0)
        {
            Print("Position size is zero after normalization - skipping SELL");
            return;
        }

        // Compute SL/TP as price levels (not pips)
        double slPrice = price * (1.0 + LossLimitPercent / 100.0);
        double tpPrice = price * (1.0 - ProfitTargetPercent / 100.0);

        TradeResult result = ExecuteMarketOrder(TradeType.Sell, goldSymbol.Name, volume, null, slPrice, tpPrice);
        if (result.IsSuccessful)
        {
            activePosition = result.Position;
            lastTradeType = TradeType.Sell;
            entryPrice = price;
            entryTime = time;
            lastTrailingStep = 0;

            Print($"SELL position opened at {price:F2} at {time:G}");
            Print($"  SL/TP at open - SL: {(activePosition.StopLoss.HasValue ? activePosition.StopLoss.Value.ToString("F2") : "None")}, TP: {(activePosition.TakeProfit.HasValue ? activePosition.TakeProfit.Value.ToString("F2") : "None")}");
        }
        else
        {
            Print($"ERROR: SELL order failed - {result.Error}");
        }
    }

    private void ClosePosition()
    {
        if (activePosition != null)
        {
            double exitPrice = lastTradeType == TradeType.Buy ? goldSymbol.Bid : goldSymbol.Ask;
            double profit = activePosition.NetProfit;
            double commission = activePosition.Commissions;
            long vol = (long)activePosition.VolumeInUnits;
            DateTime exitTime = Server.Time;

            WriteTradeLog(lastTradeType, entryPrice, exitPrice, vol, entryTime, exitTime, profit, commission);

            ClosePosition(activePosition);
            activePosition = null;
            entryPrice = 0;
            lastTrailingStep = 0;
            barsToWaitBeforeTrade = RestPeriodBars;  // Wait configured bars before next trade
            Print($"Position closed. Starting {RestPeriodBars}-bar rest period...");
        }
    }

    protected override void OnStop()
    {
        if (activePosition != null)
        {
            ClosePosition();
        }
        Print("VIX-Gold Bot Stopped");
    }
}