using ErrorOr;

namespace ShopInventory.Common.Errors;

public static partial class Errors
{
    /// <summary>Failures reading the sales rep budgets, setting them, importing a workbook or emailing them.</summary>
    public static class RepBudgets
    {
        /// <summary>Far above what any one store buys in a month, so only a slip of the keyboard reaches it.</summary>
        public const decimal MaximumMonthBudget = 10_000_000m;

        /// <summary>The largest budget workbook accepted.</summary>
        public const int MaximumWorkbookBytes = 5 * 1024 * 1024;

        public static readonly Error DayOutOfRange =
            Error.Validation("RepBudgets.DayOutOfRange", "Choose a day between 2020 and 2100.");

        public static readonly Error FutureDay =
            Error.Validation("RepBudgets.FutureDay", "The budget report can only be read for today or a day already past.");

        public static readonly Error ChainNameRequired =
            Error.Validation("RepBudgets.ChainNameRequired", "Give the chain a name, as its budget workbook calls it.");

        public static Error ChainNameTaken(string name) =>
            Error.Conflict("RepBudgets.ChainNameTaken", $"There is already a chain called {name}. Open it to change its budget.");

        public static Error ChainNotFound(int id) =>
            Error.NotFound("RepBudgets.ChainNotFound", $"Chain {id} does not exist.");

        public static Error RepNotFound(Guid id) =>
            Error.Validation("RepBudgets.RepNotFound", $"User {id} is not an active user who can own a chain.");

        public static readonly Error StoreLabelRequired =
            Error.Validation("RepBudgets.StoreLabelRequired", "Every store needs the name it is reported under.");

        public static Error StoreRepeated(string label) =>
            Error.Validation("RepBudgets.StoreRepeated", $"{label} is listed twice. List each store once.");

        public static Error StoreNotInChain(int id) =>
            Error.Validation("RepBudgets.StoreNotInChain", $"Store {id} is not one of this chain's stores.");

        public static Error CustomerRepeated(string cardCode, string label, string other) =>
            Error.Conflict("RepBudgets.CustomerRepeated", $"{label} and {other} are both {cardCode}. A customer's sales can only count for one store.");

        public static Error BudgetOutOfRange(string label) =>
            Error.Validation("RepBudgets.BudgetOutOfRange", $"{label}: a budget must be between 0 and {MaximumMonthBudget:N0}. Leave it empty for none.");

        public static readonly Error WorkbookEmpty =
            Error.Validation("RepBudgets.WorkbookEmpty", "Choose the budget workbook to read.");

        public static readonly Error WorkbookTooLarge =
            Error.Validation("RepBudgets.WorkbookTooLarge", $"A budget workbook must be under {MaximumWorkbookBytes / 1024 / 1024} MB.");

        public static readonly Error WorkbookUnreadable =
            Error.Validation("RepBudgets.WorkbookUnreadable", "That file could not be opened as an Excel workbook (.xlsx).");

        public static Error WorkbookNoBudgetColumn(string month) =>
            Error.Validation("RepBudgets.WorkbookNoBudgetColumn", $"No sheet in the workbook has a \"{month} Budget\" column heading.");

        public static readonly Error SapNotAnswering =
            Error.Failure("RepBudgets.SapNotAnswering", "SAP did not answer in time with the month's invoices. Try again in a few minutes.");

        public static Error SapFailed(string detail) =>
            Error.Failure("RepBudgets.SapFailed", $"The month's invoices could not be read from SAP: {detail}");

        public static readonly Error NoRecipients =
            Error.Validation("RepBudgets.NoRecipients", "Nobody is set to get the budget email: add a management address or send it to the reps.");

        public static readonly Error EmailNotDelivered =
            Error.Failure("RepBudgets.EmailNotDelivered", "The budget email was not accepted for any recipient. Check the email settings.");

        public static Error InvalidEmail(string address) =>
            Error.Validation("RepBudgets.InvalidEmail", $"{address} is not an email address.");
    }
}
