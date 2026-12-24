using System.Globalization;
using NCalc;

namespace PunchDesk.Data;

internal sealed class ScoringFormula
{
    private readonly Func<Inputs, decimal> _calculate;

    private ScoringFormula(Func<Inputs, decimal> calculate) => _calculate = calculate;

    private readonly record struct Inputs(decimal Place, decimal LeaderTime, decimal Time);

    internal static ScoringFormula? Parse(string? source)
    {
        if (source is null)
            return null;
        if (source.Length > 400 || source.Count(character => character == '(') > 30)
            throw new RegistrationException("Формула має містити до 400 символів і 30 дужок, що відкриваються.");
        try
        {
            var expression = new Expression(source, CultureInfo.InvariantCulture)
            {
                Options = ExpressionOptions.DecimalAsDefault | ExpressionOptions.DisallowSingleEquals
            };
            var tree = expression.GetLogicalExpression()
                ?? throw new RegistrationException("Не вдалося прочитати формулу.");
            return new ScoringFormula(Compile(tree, 0));
        }
        catch (Exception error) when (error is NCalc.Exceptions.NCalcException or ArgumentException)
        {
            throw new RegistrationException($"Помилка у формулі · {error.Message}");
        }
    }

    internal int Evaluate(int place, TimeSpan leader, TimeSpan time)
    {
        try
        {
            var points = _calculate(new Inputs(place, leader.Ticks / (decimal)TimeSpan.TicksPerSecond,
                time.Ticks / (decimal)TimeSpan.TicksPerSecond));
            if (points < 0)
                throw new RegistrationException("Формула повернула від’ємні бали.");
            return (int)Math.Round(points, MidpointRounding.AwayFromZero);
        }
        catch (DivideByZeroException)
        {
            throw new RegistrationException("Ділення на нуль у формулі балів.");
        }
        catch (OverflowException)
        {
            throw new RegistrationException("Значення у формулі балів завелике.");
        }
    }

    private static Func<Inputs, decimal> Compile(LogicalExpression expression, int depth)
    {
        if (depth > 24)
            throw new RegistrationException("Формула має забагато вкладених операцій.");
        return expression switch
        {
            ValueExpression { Value: int or long or decimal } value =>
                Constant(Convert.ToDecimal(value.Value, CultureInfo.InvariantCulture)),
            Identifier identifier => identifier.Name switch
            {
                "place" => input => input.Place,
                "leader_time" => input => input.LeaderTime,
                "time" => input => input.Time,
                _ => throw new RegistrationException($"Невідома змінна «{identifier.Name}».")
            },
            BinaryExpression binary => Binary(binary.Type, Compile(binary.LeftExpression, depth + 1),
                Compile(binary.RightExpression, depth + 1)),
            UnaryExpression unary => Unary(unary.Type, Compile(unary.Expression, depth + 1)),
            Function function => Call(function.Identifier.Name, function.Parameters.Select(parameter => Compile(parameter, depth + 1)).ToArray()),
            _ => throw new RegistrationException("Формули приймають числа, змінні, арифметичні операції та дозволені функції.")
        };
    }

    private static Func<Inputs, decimal> Constant(decimal value) => _ => value;

    private static Func<Inputs, decimal> Binary(BinaryExpressionType operation, Func<Inputs, decimal> left, Func<Inputs, decimal> right) =>
        operation switch
        {
            BinaryExpressionType.Plus => x => left(x) + right(x),
            BinaryExpressionType.Minus => x => left(x) - right(x),
            BinaryExpressionType.Times => x => left(x) * right(x),
            BinaryExpressionType.Div => x => left(x) / right(x),
            BinaryExpressionType.Equal => x => left(x) == right(x) ? 1 : 0,
            BinaryExpressionType.NotEqual => x => left(x) != right(x) ? 1 : 0,
            BinaryExpressionType.Greater => x => left(x) > right(x) ? 1 : 0,
            BinaryExpressionType.GreaterOrEqual => x => left(x) >= right(x) ? 1 : 0,
            BinaryExpressionType.Lesser => x => left(x) < right(x) ? 1 : 0,
            BinaryExpressionType.LesserOrEqual => x => left(x) <= right(x) ? 1 : 0,
            _ => throw new RegistrationException("У формулі доступні +, -, *, / і порівняння.")
        };

    private static Func<Inputs, decimal> Unary(UnaryExpressionType operation, Func<Inputs, decimal> operand) => operation switch
    {
        UnaryExpressionType.Negate => x => -operand(x),
        UnaryExpressionType.Positive => operand,
        _ => throw new RegistrationException("Унарна операція у формулі не підтримується.")
    };

    private static Func<Inputs, decimal> Call(string name, Func<Inputs, decimal>[] arguments) =>
        (name.ToLowerInvariant(), arguments.Length) switch
        {
            ("min", 2) => x => Math.Min(arguments[0](x), arguments[1](x)),
            ("max", 2) => x => Math.Max(arguments[0](x), arguments[1](x)),
            ("round", 1) => x => Math.Round(arguments[0](x), MidpointRounding.AwayFromZero),
            ("round", 2) => x => Round(arguments[0](x), arguments[1](x)),
            ("ceil", 1) => x => Math.Ceiling(arguments[0](x)),
            ("floor", 1) => x => Math.Floor(arguments[0](x)),
            ("if", 3) => x => arguments[0](x) != 0 ? arguments[1](x) : arguments[2](x),
            _ => throw new RegistrationException($"Невідома функція або кількість аргументів · {name}.")
        };

    private static decimal Round(decimal value, decimal digits)
    {
        if (digits is < 0 or > 10 || digits != Math.Truncate(digits))
            throw new RegistrationException("Round приймає від 0 до 10 десяткових знаків.");
        return Math.Round(value, (int)digits, MidpointRounding.AwayFromZero);
    }
}
