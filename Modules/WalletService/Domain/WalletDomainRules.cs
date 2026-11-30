using WalletService.Models;

namespace WalletService.Domain
{
    /// <summary>
    /// Pure domain helpers for coin rounding and ledger balance invariants.
    /// </summary>
    public static class WalletDomainRules
    {
        public static decimal RoundCoins(decimal amount) =>
            Math.Round(amount, 2, MidpointRounding.AwayFromZero);

        public static bool CanDebit(decimal balance, decimal amount) =>
            amount > 0m && RoundCoins(balance) >= RoundCoins(amount);

        public static decimal ComputeLedgerBalance(decimal openingBalance, IEnumerable<WalletTransaction> transactions)
        {
            decimal total = openingBalance;
            foreach (var txn in transactions)
            {
                if (string.Equals(txn.Type, "CREDIT", StringComparison.OrdinalIgnoreCase))
                    total += txn.Amount;
                else if (string.Equals(txn.Type, "DEBIT", StringComparison.OrdinalIgnoreCase))
                    total -= txn.Amount;
            }
            return RoundCoins(total);
        }
    }
}
