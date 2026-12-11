using System.Globalization;
using SeatHold.Core;

namespace SeatHold.LoadDemo;

internal sealed record DemoOptions(Uri? Api, int Buyers, int LateBuyers, int Rows, int PerRow, int Seed)
{
    public static DemoOptions Parse(string[] args)
    {
        var o = new DemoOptions(null, Buyers: 1000, LateBuyers: 300, Rows: 10, PerRow: 10, Seed: 42);
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            int Int() => int.Parse(Next(), CultureInfo.InvariantCulture);

            o = args[i] switch
            {
                "--api" => o with { Api = new Uri(Next()) },
                "--buyers" => o with { Buyers = Int() },
                "--late-buyers" => o with { LateBuyers = Int() },
                "--rows" => o with { Rows = Int() },
                "--per-row" => o with { PerRow = Int() },
                "--seed" => o with { Seed = Int() },
                var other => throw new ArgumentException(
                    $"don't know '{other}'. Options: --api URL --buyers N --late-buyers N --rows N --per-row N --seed N"),
            };
        }
        return o;
    }
}

internal static class SeatMapPrinter
{
    // . free   h held   # sold
    public static void Print(IReadOnlyList<(string Seat, SeatStatus Status)> map)
    {
        Console.WriteLine();
        foreach (var row in map.GroupBy(s => SeatIds.RowOf(s.Seat)))
        {
            var cells = row.Select(s => s.Status switch
            {
                SeatStatus.Available => '.',
                SeatStatus.Held => 'h',
                _ => '#',
            });
            Console.WriteLine($"  {row.Key,-2} {string.Join(' ', cells)}");
        }
        Console.WriteLine(
            $"     free {map.Count(s => s.Status == SeatStatus.Available)}, " +
            $"held {map.Count(s => s.Status == SeatStatus.Held)}, " +
            $"sold {map.Count(s => s.Status == SeatStatus.Sold)}   (. free, h held, # sold)");
        Console.WriteLine();
    }
}
