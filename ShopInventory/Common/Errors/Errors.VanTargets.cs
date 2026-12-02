using ErrorOr;

namespace ShopInventory.Common.Errors;

public static partial class Errors
{
    /// <summary>Failures setting what the trucks are expected to sell in a month.</summary>
    public static class VanTargets
    {
        /// <summary>The highest month target taken: several times what the whole fleet sells, so only a slip of the keyboard reaches it.</summary>
        public const decimal MaximumMonthTarget = 10_000_000m;

        public static Error MonthOutOfRange =>
            Error.Validation(
                "VanTargets.MonthOutOfRange",
                "Choose a month between 2020 and 2100.");

        public static Error TargetNegative =>
            Error.Validation(
                "VanTargets.TargetNegative",
                "A target cannot be negative. Leave it blank to clear it.");

        public static Error TargetTooLarge =>
            Error.Validation(
                "VanTargets.TargetTooLarge",
                $"A month target above {MaximumMonthTarget:N0} is more than the whole fleet sells. Check the figure.");

        public static Error RouteRepeated =>
            Error.Validation(
                "VanTargets.RouteRepeated",
                "A truck is listed twice. Send each truck's target once.");

        public static Error RouteNotFound(int routeId) =>
            Error.NotFound(
                "VanTargets.RouteNotFound",
                $"Route {routeId} no longer exists. Reload the page.");
    }
}
