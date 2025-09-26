// Copyright QUANTOWER LLC. © 2017-2023. All rights reserved.

using System;
using System.Collections.Generic;
using System.Linq;
using TradingPlatform.BusinessLayer;

namespace imbalanceClustersStrategy
{

    public class imbalanceClustersStrategy : Strategy
    {
        [InputParameter("Symbol", 1)]
        public Symbol Symbol;

        [InputParameter("Account", 2)]
        public Account Account;


        [InputParameter("Trade Quantity", 3, 0.001, 100000,0.001,4)]
        public double TradeQuantity = 0.01;

        
        [InputParameter("SLTP Ticks", 5, 1, 100000, 1, 3)]
        public double SLTPTicks = 4;
        [InputParameter("Imbalance Ratio", 15, 2, 10, 1, 2)]
        public double ImbalanceRatio = 3;
        [InputParameter("Multiplier", 5, 2, 100, 1, 2)]
        public double Multiplier = 2;
        [InputParameter("Max Loss Trades", 6, 4, 100, 1, 0)]
        public double MaxLossTrades = 4;
        [InputParameter("Skip Zeros")]
        public bool SkipZeros = true;
        [InputParameter("Use Only stacked Imbalances")]
        public bool UseOnlyStackedImbalances = true;

        [InputParameter("Window Size", 8, 1, 100, 1, 0)]
        public double WindowSize = 3;

        class StackedImbalance
        {
            public DateTime time;
            public double low;
            public double high;
            public bool isBullish;
            public bool isFilled;
        }

        private List<StackedImbalance> stackedImbalances = new List<StackedImbalance>();
        private class TfState
        {
            public HistoricalData Hd;
            public IVolumeAnalysisCalculationProgress VolumeAnalysisCalculationProgress;
        }
        private volatile bool placingOrder;

        private TfState state;
        private int consuctiveLossTrades;
        private double currentTradeQuantity;

        //public override string[] MonitoringConnectionsIds => new string[] { Symbol?.Id, Account?.Id };
        public imbalanceClustersStrategy()
            : base()
        {
            // Defines strategy's name and description.
            this.Name = "ImbalanceClustersStrategy";
            this.Description = "ImbalanceClustersStrategy";
        }
        protected override void OnCreated()
        {
            Log("Strategy Created...", StrategyLoggingLevel.Info);
            Core.Instance.Loggers.Log("_______________started________________");

        }
        protected override void OnRun()
        {
            Log("Strategy starting...", StrategyLoggingLevel.Info);

            if (Symbol == null || Account == null)
            {
                Log("Incorrect input params", StrategyLoggingLevel.Error);
                //Stop();
                //return;
            }
            Log("Params validated...", StrategyLoggingLevel.Info);

            consuctiveLossTrades = 0;
            currentTradeQuantity = TradeQuantity;
            DateTime from = Core.Instance.TimeUtils.DateTimeUtcNow.AddHours(-6);
            state = MakeTfState(Symbol.GetHistory(Period.MIN1, Symbol.HistoryType, from));

            Symbol.NewLast += HistoricalData_NewHistoryItem;
            Core.PositionAdded += Core_PositionAdded;
            Core.PositionRemoved += Core_PositionRemoved;
            Core.OrdersHistoryAdded += this.Core_OrdersHistoryAdded;
            Symbol.NewQuote += OnQuoteHanlder;
            Log("Events handlers added...", StrategyLoggingLevel.Info);

        }

        private void OnQuoteHanlder(Symbol symbol, Quote last)
        {
            Log($"ON Quote handler...{last.Bid}", StrategyLoggingLevel.Info);

            
            

            CheckCloseOnProfit(symbol.Bid, symbol.Ask);


            if (state.VolumeAnalysisCalculationProgress == null || state.VolumeAnalysisCalculationProgress.State != VolumeAnalysisCalculationState.Finished)
            {
                Log("Volume analysis is not ready", StrategyLoggingLevel.Error);
                return;
            }

            var pos1 = Core.Instance.Positions.FirstOrDefault(p => p.Symbol == this.Symbol);
            if (pos1 != null)
            {
                Log($"there is open position {pos1.GrossPnL} id: {pos1.Id}, return", StrategyLoggingLevel.Info);
                return;
            }

            Log("Strategy running ------------------", StrategyLoggingLevel.Info);
            //CheckForImbalanceMitigation(last.Bid);

            // check for stacked imbalances if curr price touches take trades for bearish take buy side

            var levels = this.state.Hd[0].VolumeAnalysisData.PriceLevels;
            // Check if the current price exists in the levels dictionary
            if (levels.TryGetValue(last.Bid, out VolumeAnalysisItem currentItem))
            {
                // Log only the data for the current price
                //Log($"Current price {last.Price} - BuyVolume: {currentItem.BuyVolume}, SellVolume: {currentItem.SellVolume}, Delta: {currentItem.Delta}", StrategyLoggingLevel.Info);
                var prices = new List<double>(levels.Keys);
                prices.Sort();

                // Find the index of the current price
                int currentIndex = prices.IndexOf(last.Bid);

                int j = 0;
                foreach (var price in prices)
                {
                    var item = levels[price];
                    Log($"i: {j} level : {price} cur idx: {currentIndex} >>  {item.SellVolume} || {item.BuyVolume} ");
                    j++;
                    //Log($"Price Level: {price}, BuyVolume: {item.BuyVolume}, SellVolume: {item.SellVolume}, Delta: {item.Delta}", StrategyLoggingLevel.Info);
                }
                Log("____________________________________________________________________");
                Log("__________________________fiding the imbalance ------------------------------");

                // Check for level above
                if (currentIndex < prices.Count - 1)
                {
                    double priceAbove = prices[currentIndex + 1];
                    VolumeAnalysisItem itemAbove = levels[priceAbove];
                    //Log($"Level ABOVE {priceAbove} - BuyVolume: {itemAbove.BuyVolume}, SellVolume: {itemAbove.SellVolume}, Delta: {itemAbove.Delta}", StrategyLoggingLevel.Info);
                    double aboveBuyVolume = itemAbove.BuyVolume;
                    Log($"DEBUG: above right buy: {aboveBuyVolume} --cur left sell{currentItem.SellVolume} tick={Symbol.TickSize}", StrategyLoggingLevel.Info);

                    if (SkipZeros && (aboveBuyVolume == 0 || currentItem.SellVolume == 0))
                    {
                        // Skip imbalance check if the above buy volume is zero
                        return;
                    }
                    if (!UseOnlyStackedImbalances && currentItem.SellVolume - aboveBuyVolume > ImbalanceRatio * aboveBuyVolume)
                    {
                        Log($"BEARISH!! IMBALANCE at cur: {last.Bid} -- UP: {priceAbove}: {currentItem.SellVolume} vs {aboveBuyVolume}", StrategyLoggingLevel.Info);

                        var openPosition = Core.Instance.Positions.FirstOrDefault(pos => pos.Symbol == this.Symbol);
                        Log($"Open positions count: {Core.Instance.Positions.Count()}", StrategyLoggingLevel.Info);


                        PlaceMarketOrder(last.Bid, Side.Sell, this.TradeQuantity);
                        Log("Would place SELL order here", StrategyLoggingLevel.Info);



                    }
                }


                if (currentIndex > 0)
                {
                    double priceBelow = prices[currentIndex - 1];
                    VolumeAnalysisItem itemBelow = levels[priceBelow];
                    //Log($"Level BELOW {priceBelow} - BuyVolume: {itemBelow.BuyVolume}, SellVolume: {itemBelow.SellVolume}, Delta: {itemBelow.Delta}", StrategyLoggingLevel.Info);
                    double belowSellVolume = itemBelow.SellVolume;
                    Log($"DEBUG: below left sell:  {belowSellVolume} -- cur right buy: {currentItem.BuyVolume} price. {last.Bid}", StrategyLoggingLevel.Info);

                    if (SkipZeros && (belowSellVolume == 0 || currentItem.BuyVolume == 0))
                    {
                        // Skip imbalance check if the above buy volume is zero
                        return;
                    }
                    if (!UseOnlyStackedImbalances && currentItem.BuyVolume - belowSellVolume > ImbalanceRatio * belowSellVolume)
                    {
                        Log($"BULLISH!! IMBALANCE at cur: {last.Bid}-- D:{priceBelow} : {currentItem.BuyVolume} vs {belowSellVolume}", StrategyLoggingLevel.Info);

                        PlaceMarketOrder(last.Bid, Side.Buy, this.TradeQuantity);
                        Log("Would place BUY order here", StrategyLoggingLevel.Info);

                    }

                }
                Log("__________________________fiding Stacked imbalance ------------------------------");

                int stackedBullishCount = 0;
                int idxStart = currentIndex;
                int counter = 0;
                double low = prices[currentIndex];
                for (int i = idxStart; counter < this.WindowSize && i > 0; i--)
                {
                    counter++;
                    double priceBelow = prices[i - 1];
                    VolumeAnalysisItem itemBelow = levels[priceBelow];
                    double belowSellVolume = itemBelow.SellVolume;
                    double curBuyVolume = levels[prices[i]].BuyVolume;

                    if (SkipZeros && (belowSellVolume == 0 || curBuyVolume == 0))
                    {

                        break;
                    }
                    if ((curBuyVolume - belowSellVolume > ImbalanceRatio * belowSellVolume))
                    {
                        stackedBullishCount += 1;
                        low = prices[i];
                        if (stackedBullishCount == WindowSize) break;
                    }
                    else
                    {
                        break;
                    }
                }

                counter = stackedBullishCount;
                double high = prices[currentIndex];
                for (int i = idxStart + 1; counter < this.WindowSize && i < prices.Count; i++)
                {
                    counter++;
                    double priceBelow = prices[i - 1];
                    VolumeAnalysisItem itemBelow = levels[priceBelow];
                    double belowSellVolume = itemBelow.SellVolume;
                    double curBuyVolume = levels[prices[i]].BuyVolume;

                    if (SkipZeros && (belowSellVolume == 0 || curBuyVolume == 0))
                    {
                        break;
                    }
                    if ((curBuyVolume - belowSellVolume > ImbalanceRatio * belowSellVolume))
                    {
                        stackedBullishCount += 1;
                        high = prices[i];
                        if (stackedBullishCount == WindowSize) break;
                    }
                    else
                    {
                        break;
                    }
                }

                if (stackedBullishCount >= this.WindowSize)
                {
                    //stackedImbalances.Add(new StackedImbalance { time = last.Time, low = low, high = high, isBullish = true, isFilled = false });
                    PlaceMarketOrder(last.Bid, Side.Buy, this.TradeQuantity);

                    Log($"new bullish stacked imbalance added: {last.Time.ToString()} - low: {low} - High : {high}, bull : true", StrategyLoggingLevel.Info);


                }

                // Bearish stacked imbalance detection
                int stackedBearishCount = 0;
                int idxStartBear = currentIndex;
                int counterBear = 0;
                double lowBear = prices[currentIndex];

                // Scan below for bearish stack
                for (int i = idxStartBear - 1; counterBear < this.WindowSize && i > 0; i--)
                {
                    counterBear++;
                    double priceAbove = prices[i + 1];
                    VolumeAnalysisItem itemAbove = levels[priceAbove];
                    double belowBuyVolume = itemAbove.BuyVolume;
                    double curSellVolume = levels[prices[i]].SellVolume;

                    if (SkipZeros && (belowBuyVolume == 0 || curSellVolume == 0))
                    {
                        break;
                    }
                    if ((curSellVolume - belowBuyVolume > ImbalanceRatio * belowBuyVolume))
                    {
                        stackedBearishCount += 1;
                        lowBear = prices[i];
                        if (stackedBearishCount == WindowSize) break;

                    }
                    else
                    {
                        break;
                    }
                }

                counterBear = stackedBearishCount;
                double highBear = prices[currentIndex];
                // Scan above for bearish stack
                for (int i = idxStartBear; counterBear < this.WindowSize && i < prices.Count - 1; i++)
                {
                    counterBear++;
                    double priceAbove = prices[i + 1];
                    VolumeAnalysisItem itemAbove = levels[priceAbove];
                    double aboveBuyVolume = itemAbove.BuyVolume;
                    double curSellVolume = levels[prices[i]].SellVolume;

                    if (SkipZeros && (aboveBuyVolume == 0 || curSellVolume == 0))
                    {
                        break;
                    }
                    if ((curSellVolume - aboveBuyVolume > ImbalanceRatio * aboveBuyVolume))
                    {
                        stackedBearishCount += 1;
                        highBear = prices[i];
                        if (stackedBearishCount == WindowSize) break;
                    }
                    else
                    {
                        break;
                    }
                }

                if (stackedBearishCount >= this.WindowSize)
                {
                    //stackedImbalances.Add(new StackedImbalance { time = last.Time, low = lowBear, high = highBear, isBullish = false, isFilled = false });
                    PlaceMarketOrder(last.Bid, Side.Sell, this.TradeQuantity);

                    Log("---------->>>>>>>>>>>>>>>>>>>>>>>><<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<------------");
                    Log($"new bearish stacked imbalance added: {last.Time.ToString()} - low: {lowBear} - High : {highBear}, bull : false", StrategyLoggingLevel.Info);
                }

            }
            else
            {
                Log("!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!");
            }
        }
        private void Core_OrdersHistoryAdded(OrderHistory obj) {
            this.placingOrder = false;
            Log($"Order added---: {obj.Id}, Side: {obj.Side}, Price: {obj.Price} sl:{obj.StopLoss} tp:{obj.TakeProfit}", StrategyLoggingLevel.Info);
        }
        private void Core_PositionRemoved(Position obj)
        {   if (obj.GrossPnLTicks < 0)
            {
                consuctiveLossTrades++;
                currentTradeQuantity = TradeQuantity * Math.Pow(Multiplier, consuctiveLossTrades);
                Log($"****Position closed: Side: {obj.Side} PnL ticks: {obj.GrossPnLTicks}  consuctive losses : {consuctiveLossTrades} quantity: {currentTradeQuantity}", StrategyLoggingLevel.Trading);

                if (consuctiveLossTrades >= MaxLossTrades)
                {
                    Log($"******Max loss trades reached: {consuctiveLossTrades}. Stopping strategy.", StrategyLoggingLevel.Error);
                    Stop();
                    return;
                }
            }
            else
            {
                consuctiveLossTrades = 0; // reset on profit
                this.currentTradeQuantity = TradeQuantity; // reset to base quantity
            }
        }
        private void Core_PositionAdded(Position obj)
        {

            placingOrder = false;
            Log($"Position opened :)): {obj.Id}, Side: {obj.Side}, Entry Price: {obj.OpenPrice} , pnl ticks :{obj.GrossPnLTicks} sl : {obj.StopLoss} tp:{obj.TakeProfit}", StrategyLoggingLevel.Info);
        }

        protected override void OnStop()
        {
            if (this.Symbol != null)
            {
                this.Symbol.NewLast -= HistoricalData_NewHistoryItem;
                Core.PositionAdded -= this.Core_PositionAdded;
                Core.PositionRemoved -= this.Core_PositionRemoved;
                Core.OrdersHistoryAdded -= this.Core_OrdersHistoryAdded;
                this.Symbol.NewQuote -= OnQuoteHanlder;
            }
        }

        protected override void OnRemove()
        {
            this.Symbol = null;
            this.Account = null;
        }
        protected override List<StrategyMetric> OnGetMetrics()
        {
            List<StrategyMetric> result = base.OnGetMetrics();

            return result;
        }

        private TfState MakeTfState(HistoricalData hd)
        {
            return new TfState
            {
                Hd = hd,
                VolumeAnalysisCalculationProgress = Core.Instance.VolumeAnalysis.CalculateProfile(hd)
            };
        }
        private void CheckForImbalanceMitigation(double currentPrice)
        {
            if (stackedImbalances.Count == 0)
                return;

            Log($"Checking {stackedImbalances.Count} stacked imbalances for mitigation at price {currentPrice}", StrategyLoggingLevel.Info);

            // Create a new list to store imbalances that should be kept
            List<StackedImbalance> remainingImbalances = new List<StackedImbalance>();

            foreach (var imbalance in stackedImbalances)
            {
                bool isFilled = false;

                // Check if price has entered the imbalance zone
                if (imbalance.isBullish)
                {
                    // For bullish imbalances, we take a sell trade if price touches the zone
                    if (currentPrice <= imbalance.high)
                    {
                        Log($"TRADE OPPORTUNITY: Price {currentPrice} has touched BULLISH imbalance zone {imbalance.low}-{imbalance.high} created at {imbalance.time}", StrategyLoggingLevel.Info);

                        // Take sell trade because price is mitigating a bullish imbalance
                        if (!imbalance.isFilled)
                        {
                            Log($"Taking SELL trade on bullish imbalance mitigation", StrategyLoggingLevel.Info);
                            PlaceMarketOrder(currentPrice, Side.Sell, this.TradeQuantity);
                        }

                        isFilled = true;
                    }
                }
                else // Bearish imbalance
                {
                    // For bearish imbalances, we take a buy trade if price touches the zone
                    if (currentPrice >= imbalance.low )
                    {
                        Log($"TRADE OPPORTUNITY: Price {currentPrice} has touched BEARISH imbalance zone {imbalance.low}-{imbalance.high} created at {imbalance.time}", StrategyLoggingLevel.Info);

                        // Take buy trade because price is mitigating a bearish imbalance
                        if (!imbalance.isFilled)
                        {
                            Log($"Taking BUY trade on bearish imbalance mitigation", StrategyLoggingLevel.Info);
                            PlaceMarketOrder(currentPrice, Side.Buy, this.TradeQuantity);
                        }

                        isFilled = true;
                    }
                }

                // Keep unfilled imbalances
                if (!isFilled)
                {
                    remainingImbalances.Add(imbalance);
                }
                else
                {
                    Log($"Imbalance created at {imbalance.time} ({(imbalance.isBullish ? "bullish" : "bearish")}) has been filled and removed", StrategyLoggingLevel.Info);
                }
            }

            // Update the imbalances list to only contain unfilled imbalances
            if (stackedImbalances.Count != remainingImbalances.Count)
            {
                Log($"Removed {stackedImbalances.Count - remainingImbalances.Count} filled imbalances", StrategyLoggingLevel.Info);
                stackedImbalances = remainingImbalances;
            }
        }
        private void HistoricalData_NewHistoryItem(Symbol symbol, Last last)
        {
            Log($"ON last handler...{last.Price}", StrategyLoggingLevel.Info);
            var pos1 = Core.Instance.Positions.FirstOrDefault(p => p.Symbol == this.Symbol);

            if (pos1.Id != null) return;

            CheckCloseOnProfit(symbol.Bid, symbol.Ask);


           
            if (state.VolumeAnalysisCalculationProgress == null || state.VolumeAnalysisCalculationProgress.State != VolumeAnalysisCalculationState.Finished)
            {
                Log("Volume analysis is not ready", StrategyLoggingLevel.Info);
                return;
            }
            //CheckForImbalanceMitigation(last.Price);

            // check for stacked imbalances if curr price touches take trades for bearish take buy side

            var levels = this.state.Hd[0].VolumeAnalysisData.PriceLevels;
            // Check if the current price exists in the levels dictionary
            if (levels.TryGetValue(last.Price, out VolumeAnalysisItem currentItem))
            {
                // Log only the data for the current price
                //Log($"Current price {last.Price} - BuyVolume: {currentItem.BuyVolume}, SellVolume: {currentItem.SellVolume}, Delta: {currentItem.Delta}", StrategyLoggingLevel.Info);
                var prices = new List<double>(levels.Keys);
                prices.Sort();

                // Find the index of the current price
                int currentIndex = prices.IndexOf(last.Price);

                int j = 0;
                foreach (var price in prices)
                {
                    var item = levels[price];
                    Log($"i: {j} level : {price} cur idx: {currentIndex} >>  {item.SellVolume} || {item.BuyVolume} ");
                    j++;
                    //Log($"Price Level: {price}, BuyVolume: {item.BuyVolume}, SellVolume: {item.SellVolume}, Delta: {item.Delta}", StrategyLoggingLevel.Info);
                }
                Log("__________________________fiding the imbalance ------------------------------");

                // Check for level above
                if (currentIndex < prices.Count - 1)
                {
                    double priceAbove = prices[currentIndex + 1];
                    VolumeAnalysisItem itemAbove = levels[priceAbove];
                    //Log($"Level ABOVE {priceAbove} - BuyVolume: {itemAbove.BuyVolume}, SellVolume: {itemAbove.SellVolume}, Delta: {itemAbove.Delta}", StrategyLoggingLevel.Info);
                    double aboveBuyVolume = itemAbove.BuyVolume;
                    Log($"DEBUG: above right buy: {aboveBuyVolume} --cur left sell{currentItem.SellVolume} tick={Symbol.TickSize}", StrategyLoggingLevel.Info);

                    if (SkipZeros && ( aboveBuyVolume == 0 || currentItem.SellVolume == 0))
                    {
                        // Skip imbalance check if the above buy volume is zero
                        return;
                    }
                    if (!UseOnlyStackedImbalances && currentItem.SellVolume - aboveBuyVolume > ImbalanceRatio * aboveBuyVolume)
                    {
                        Log($"BEARISH!! IMBALANCE at cur: {last.Price} -- UP: {priceAbove}: {currentItem.SellVolume} vs {aboveBuyVolume}", StrategyLoggingLevel.Info);

                        var openPosition = Core.Instance.Positions.FirstOrDefault(pos => pos.Symbol == this.Symbol);
                        Log($"Open positions count: {Core.Instance.Positions.Count()}", StrategyLoggingLevel.Info);

                       
                           PlaceMarketOrder(last.Price, Side.Sell, this.TradeQuantity);
                           Log("Would place SELL order here", StrategyLoggingLevel.Info);
                        


                    }
                }

           
                if (currentIndex > 0)
                {
                    double priceBelow = prices[currentIndex - 1];
                    VolumeAnalysisItem itemBelow = levels[priceBelow];
                    //Log($"Level BELOW {priceBelow} - BuyVolume: {itemBelow.BuyVolume}, SellVolume: {itemBelow.SellVolume}, Delta: {itemBelow.Delta}", StrategyLoggingLevel.Info);
                    double belowSellVolume = itemBelow.SellVolume;
                    Log($"DEBUG: below left sell:  {belowSellVolume} -- cur right buy: {currentItem.BuyVolume} price. {last.Price}", StrategyLoggingLevel.Info);

                    if (SkipZeros && (belowSellVolume == 0 || currentItem.BuyVolume == 0))
                    {
                        // Skip imbalance check if the above buy volume is zero
                        return;
                    }
                    if (!UseOnlyStackedImbalances && currentItem.BuyVolume - belowSellVolume > ImbalanceRatio * belowSellVolume)
                    {
                        Log($"BULLISH!! IMBALANCE at cur: {last.Price}-- D:{priceBelow} : {currentItem.BuyVolume} vs {belowSellVolume}", StrategyLoggingLevel.Info);
                        
                            PlaceMarketOrder(last.Price, Side.Buy, this.TradeQuantity);
                            Log("Would place BUY order here", StrategyLoggingLevel.Info);
                        
                    }

                }
                Log("__________________________fiding Stacked imbalance ------------------------------");

                int stackedBullishCount = 0;
                int idxStart = currentIndex;
                int counter = 0;
                double low = prices[currentIndex];
                for (int i = idxStart; counter < this.WindowSize && i > 0; i--)
                {
                    counter++;
                    double priceBelow = prices[i - 1];
                    VolumeAnalysisItem itemBelow = levels[priceBelow];
                    double belowSellVolume = itemBelow.SellVolume;
                    double curBuyVolume = levels[prices[i]].BuyVolume;

                    if (SkipZeros && (belowSellVolume == 0 || curBuyVolume == 0))
                    {

                        break;
                    }
                    if ((curBuyVolume - belowSellVolume > ImbalanceRatio * belowSellVolume))
                    {
                        stackedBullishCount += 1;
                        low = prices[i];
                        if (stackedBullishCount == WindowSize) break;
                    }
                    else
                    {
                        break;
                    }
                }

                counter = stackedBullishCount;
                double high = prices[currentIndex];
                for (int i = idxStart + 1; counter < this.WindowSize && i < prices.Count; i++)
                {
                    counter++;
                    double priceBelow = prices[i - 1];
                    VolumeAnalysisItem itemBelow = levels[priceBelow];
                    double belowSellVolume = itemBelow.SellVolume;
                    double curBuyVolume = levels[prices[i]].BuyVolume;

                    if (SkipZeros && (belowSellVolume == 0 || curBuyVolume == 0))
                    {
                        break;
                    }
                    if ((curBuyVolume - belowSellVolume > ImbalanceRatio * belowSellVolume))
                    {
                        stackedBullishCount += 1;
                        high = prices[i];
                        if (stackedBullishCount == WindowSize) break;
                    }
                    else
                    {
                        break;
                    }
                }

                if(stackedBullishCount >= this.WindowSize)
                {
                    //stackedImbalances.Add(new StackedImbalance { time = last.Time, low = low, high = high, isBullish = true, isFilled = false });
                    PlaceMarketOrder(last.Price, Side.Buy, this.TradeQuantity);
                    Log($"new bullish stacked imbalance added: {last.Time.ToString()} - low: {low} - High : {high}, bull : true", StrategyLoggingLevel.Info);

                }

                // Bearish stacked imbalance detection
                int stackedBearishCount = 0;
                int idxStartBear = currentIndex;
                int counterBear = 0;
                double lowBear = prices[currentIndex];

                // Scan below for bearish stack
                for (int i = idxStartBear -1; counterBear < this.WindowSize && i > 0; i--)
                {
                    counterBear++;
                    double priceAbove= prices[i + 1];  
                    VolumeAnalysisItem itemAbove = levels[priceAbove];
                    double belowBuyVolume = itemAbove.BuyVolume;
                    double curSellVolume = levels[prices[i]].SellVolume;

                    if (SkipZeros && (belowBuyVolume == 0 || curSellVolume == 0))
                    {
                        break;
                    }
                    if ((curSellVolume - belowBuyVolume > ImbalanceRatio * belowBuyVolume))
                    {
                        stackedBearishCount += 1;
                        lowBear = prices[i];
                        if (stackedBearishCount == WindowSize) break;

                    }
                    else
                    {
                        break;
                    }
                }

                counterBear = stackedBearishCount;
                double highBear = prices[currentIndex];
                // Scan above for bearish stack
                for (int i = idxStartBear; counterBear < this.WindowSize && i < prices.Count -1; i++)
                {
                    counterBear++;
                    double priceAbove = prices[i + 1];
                    VolumeAnalysisItem itemAbove = levels[priceAbove];
                    double aboveBuyVolume = itemAbove.BuyVolume;
                    double curSellVolume = levels[prices[i]].SellVolume;

                    if (SkipZeros && (aboveBuyVolume == 0 || curSellVolume == 0))
                    {
                        break;
                    }
                    if ((curSellVolume - aboveBuyVolume > ImbalanceRatio * aboveBuyVolume))
                    {
                        stackedBearishCount += 1;
                        highBear = prices[i];
                        if (stackedBearishCount == WindowSize) break;
                    }
                    else
                    {
                        break;
                    }
                }

                if (stackedBearishCount >= this.WindowSize)
                {
                    //stackedImbalances.Add(new StackedImbalance { time = last.Time, low = lowBear, high = highBear, isBullish = false, isFilled = false });
                    Log("---------->>>>>>>>>>>>>>>>>>>>>>>><<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<------------");
                    PlaceMarketOrder(last.Price, Side.Sell, this.TradeQuantity);
                    Log($"new bearish stacked imbalance added: {last.Time.ToString()} - low: {lowBear} - High : {highBear}, bull : false", StrategyLoggingLevel.Info);
                }

            }
            else
            {
                Log("!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!");
            }
        }
        private void CheckCloseOnProfit(double bid, double ask)
        {
            var pos = Core.Instance.Positions.FirstOrDefault(p => p.Symbol == this.Symbol);
            Log("*******________open positions count: " + Core.Instance.Positions.Count());

            if (pos == null || pos.Quantity == 0)
                return;
            Log($"__________cur pos: {pos.GrossPnLTicks}");

            double tickSize = this.Symbol.TickSize;
            double price = pos.Side == Side.Buy ? bid : ask;
           

            double entry = pos.OpenPrice;

            double pnlTicks = (pos.Side == Side.Buy)
                ? (price - entry) / tickSize
                : (entry - price) / tickSize;

            Log($"Checking close on profit. Entry={entry}, Price={price}, PnL ticks={pnlTicks:F1}", StrategyLoggingLevel.Trading);
            if (pos.GrossPnLTicks >= SLTPTicks || pos.GrossPnLTicks <= -SLTPTicks)
            {
                // Partial or full close
                double closeQty = pos.Quantity;

                Core.Instance.ClosePosition(pos);
                Log($"Closed position by rule. PnL ticks={pnlTicks:F1}, closedQty={closeQty} sltpticks, {SLTPTicks}", StrategyLoggingLevel.Trading);
            }
        }


        private void PlaceMarketOrder(double price, Side tradeDirection, double size)
        {
            var pos1 = Core.Instance.Positions.FirstOrDefault(p => p.Symbol == this.Symbol);


            if(pos1 != null)
            {
                Log($"there is open position {pos1.GrossPnL} id: {pos1.Id}, return", StrategyLoggingLevel.Info);
                return;
            }
            var pos = Core.Instance.Positions.Count(p => p.Symbol == this.Symbol);
            var orders = Core.Instance.Orders.Count(o => o.Symbol == this.Symbol);

            Log($")))))&&&&****&&&&66699Previos Market Order... pos: {pos} orders: {orders}", StrategyLoggingLevel.Info);

            if (pos > 0 || orders > 0)
            {
                Log("There are existing positions or orders. Skipping new order placement.", StrategyLoggingLevel.Info);
                return;
            }


            if(placingOrder)
            {
                Log("Order placement already in progress. Skipping new order placement.", StrategyLoggingLevel.Info);
                return;
            }
            this.placingOrder = true;

            Log("_______________________________________________________________________");
            Log("_____________________________Placing order_______________________________________");
            Log("______current trade qty: " + this.currentTradeQuantity);

            try
            {
                Core.Instance.PlaceOrder(new PlaceOrderRequestParameters()
                {
                    Account = this.Account,
                    Symbol = this.Symbol,
                    Side = tradeDirection,
                    Quantity = this.currentTradeQuantity,
                    //StopLoss = SlTpHolder.CreateSL(StopLossTicks, PriceMeasurement.Offset),
                    //TakeProfit = SlTpHolder.CreateTP(TakeProfitTicks, PriceMeasurement.Offset),
                    OrderTypeId = OrderType.Market,
                    TimeInForce= TimeInForce.GTC
                });
            }
            catch (Exception ex)
            {
                Log($"Error placing order: {ex.Message}", StrategyLoggingLevel.Error);

            }
        }
        }
    }

