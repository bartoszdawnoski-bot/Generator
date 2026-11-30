using System.Globalization;
using System.Text;

namespace Winder.Simulator;

public sealed class GCodeSimulator
{
    public SimulationResult Simulate(IReadOnlyList<string> lines, SimMachineLimits? limits = null)
    {
        limits ??= new SimMachineLimits();
        var result = new SimulationResult();

        bool motorsEnabled = false;
        bool relativeMode = false;

        double currX = 0.0;
        double currY = 0.0;
        double currZGrams = 0.0;
        double currZMa = 100.0;
        double currF = 0.0;

        bool hasAnyMotion = false;
        double minX = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;

        for (int i = 0; i < lines.Count; i++)
        {
            int lineNum = i + 1;
            string raw = lines[i]?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(raw) || raw.StartsWith(';'))
                continue;

            // Kontrola kontraktu WebSocket i kultury liczb
            int byteCount = Encoding.ASCII.GetByteCount(raw);
            if (byteCount > limits.MaxLineBytes)
            {
                result.Warnings.Add($"Linia {lineNum}: przekroczono limit {limits.MaxLineBytes} B ({byteCount} B): '{raw}'.");
            }

            if (raw.Contains(','))
            {
                result.Warnings.Add($"Linia {lineNum}: wykryto przecinek (błąd kultury InvariantCulture): '{raw}'.");
            }

            var words = ParseWords(raw, lineNum, result.Warnings);
            if (words.Count == 0)
                continue;

            // 1. Komendy M (w gcode.cpp M jest sprawdzane przed G)
            if (words.TryGetValue('M', out double mVal))
            {
                int mCode = (int)mVal;
                switch (mCode)
                {
                    case 17:
                        motorsEnabled = true;
                        break;
                    case 18:
                        motorsEnabled = false;
                        break;
                    case 994:
                        // Ustawienie limitów prądu wózka/wrzeciona — akceptujemy bez ostrzeżenia
                        break;
                    default:
                        result.Warnings.Add($"Linia {lineNum}: nieobsługiwana komenda M{mCode}.");
                        break;
                }
            }

            // 2. Komendy G
            if (words.TryGetValue('G', out double gVal))
            {
                int gCode = (int)gVal;
                switch (gCode)
                {
                    case 90:
                        relativeMode = false;
                        break;

                    case 91:
                        relativeMode = true;
                        break;

                    case 92:
                        bool anyAxis = false;
                        if (words.ContainsKey('X'))
                        {
                            currX = 0.0;
                            anyAxis = true;
                        }
                        if (words.ContainsKey('Y'))
                        {
                            currY = 0.0;
                            anyAxis = true;
                        }
                        if (!anyAxis)
                        {
                            currX = 0.0;
                            currY = 0.0;
                        }
                        break;

                    case 28:
                    case 30:
                        currX = 0.0;
                        currY = 0.0;
                        break;

                    case 0:
                    case 1:
                        if (!motorsEnabled)
                        {
                            result.Warnings.Add($"Linia {lineNum}: ruch G{gCode} przy wyłączonych silnikach (brak wcześniejszego M17).");
                        }

                        if (words.TryGetValue('F', out double fVal))
                        {
                            if (fVal > 0.0) currF = fVal;
                            else result.Warnings.Add($"Linia {lineNum}: niepoprawna prędkość F={fVal}.");
                        }

                        double nextX = currX;
                        double nextY = currY;
                        double nextZGrams = currZGrams;
                        double nextZMa = currZMa;
                        bool zChanged = false;

                        if (words.TryGetValue('X', out double xVal))
                            nextX = relativeMode ? currX + xVal : xVal;

                        if (words.TryGetValue('Y', out double yVal))
                            nextY = relativeMode ? currY + yVal : yVal;

                        if (words.TryGetValue('Z', out double zVal))
                        {
                            nextZGrams = zVal;
                            nextZMa = Math.Min(GetBrakeCurrentMaFromGrams(zVal), limits.MaxBrakeCurrentMa);
                            zChanged = Math.Abs(nextZGrams - currZGrams) > 1e-9 || Math.Abs(nextZMa - currZMa) > 1e-6;
                        }

                        double dx = nextX - currX;
                        double dy = nextY - currY;
                        double totalDist = Math.Sqrt(dx * dx + dy * dy);

                        if (totalDist <= 1e-9 && !zChanged)
                            break;

                        double vX = 0.0;      // mm/s
                        double vY = 0.0;      // obr/s
                        bool clamped = false;
                        double durationSec = 0.0;

                        if (totalDist > 1e-9)
                        {
                            if (currF <= 0.0)
                            {
                                result.Warnings.Add($"Linia {lineNum}: ruch bez zdefiniowanego F (currF == 0).");
                            }
                            else
                            {
                                double speedUnitSec = currF / 60.0;
                                vX = speedUnitSec * (Math.Abs(dx) / totalDist);
                                vY = speedUnitSec * (Math.Abs(dy) / totalDist);

                                // Identyczne proporcjonalne przycięcie limitów jak w gcode.cpp
                                if (vX > limits.MaxSpeedXMmPerSec)
                                {
                                    double ratio = limits.MaxSpeedXMmPerSec / vX;
                                    vX *= ratio;
                                    vY *= ratio;
                                    clamped = true;
                                }

                                if (vY > limits.MaxSpeedYRotPerSec)
                                {
                                    double ratio = limits.MaxSpeedYRotPerSec / vY;
                                    vX *= ratio;
                                    vY *= ratio;
                                    clamped = true;
                                }

                                if (Math.Abs(dy) > 1e-9 && vY > 1e-9)
                                    durationSec = Math.Abs(dy) / vY;
                                else if (Math.Abs(dx) > 1e-9 && vX > 1e-9)
                                    durationSec = Math.Abs(dx) / vX;
                            }

                            if (!hasAnyMotion)
                            {
                                minX = Math.Min(currX, nextX);
                                maxX = Math.Max(currX, nextX);
                                hasAnyMotion = true;
                            }
                            else
                            {
                                minX = Math.Min(minX, Math.Min(currX, nextX));
                                maxX = Math.Max(maxX, Math.Max(currX, nextX));
                            }
                        }

                        bool isWindingMove = Math.Abs(dy) > 1e-9;

                        result.Segments.Add(new SimSegment(
                            LineNumber: lineNum,
                            RawCommand: raw,
                            StartX: currX,
                            EndX: nextX,
                            StartY: currY,
                            EndY: nextY,
                            StartTensionGrams: currZGrams,
                            EndTensionGrams: nextZGrams,
                            BrakeCurrentMa: nextZMa,
                            Feedrate: currF,
                            VxMmPerSec: vX,
                            VyRpm: vY * 60.0,
                            DurationSec: durationSec,
                            SpeedClamped: clamped,
                            IsWindingMove: isWindingMove
                        ));

                        result.TotalDurationSec += durationSec;
                        if (clamped) result.ClampedMovesCount++;
                        if (nextZGrams > result.MaxTensionGrams) result.MaxTensionGrams = nextZGrams;
                        if (nextZMa > result.MaxBrakeCurrentMa) result.MaxBrakeCurrentMa = nextZMa;

                        currX = nextX;
                        currY = nextY;
                        currZGrams = nextZGrams;
                        currZMa = nextZMa;
                        break;

                    default:
                        result.Warnings.Add($"Linia {lineNum}: nieobsługiwana komenda G{gCode}.");
                        break;
                }
            }
            else if (!words.ContainsKey('M'))
            {
                result.Warnings.Add($"Linia {lineNum}: zignorowano nierozpoznaną komendę '{raw}'.");
            }
        }

        result.TotalTurns = currY;
        result.MinX = hasAnyMotion ? minX : 0.0;
        result.MaxX = hasAnyMotion ? maxX : 0.0;
        result.EndedWithMotorsDisabled = !motorsEnabled;

        if (motorsEnabled)
        {
            result.Warnings.Add("Program zakończył się bez wyłączenia silników (brak M18 na końcu).");
        }

        return result;
    }

    public static double GetBrakeCurrentMaFromGrams(double targetGrams)
    {
        double targetMn = targetGrams * 9.80665;
        const double a = 0.00048;
        const double b = 0.22;
        double c = 185.0 - targetMn;

        double delta = (b * b) - (4.0 * a * c);
        double targetMa = 100.0;

        if (delta >= 0.0)
        {
            targetMa = (-b + Math.Sqrt(delta)) / (2.0 * a);
        }

        return targetMa < 100.0 ? 100.0 : targetMa;
    }

    private static Dictionary<char, double> ParseWords(string line, int lineNum, List<string> warnings)
    {
        var dict = new Dictionary<char, double>();
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        foreach (var token in tokens)
        {
            if (token.StartsWith(';'))
                break;

            char letter = char.ToUpperInvariant(token[0]);
            if (!char.IsLetter(letter))
            {
                warnings.Add($"Linia {lineNum}: nieprawidłowy token '{token}'.");
                continue;
            }

            if (token.Length == 1)
            {
                dict[letter] = 0.0;
                continue;
            }

            if (double.TryParse(token.AsSpan(1), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                dict[letter] = value;
            }
            else
            {
                warnings.Add($"Linia {lineNum}: nie udało się sparsować liczby w tokenie '{token}'.");
            }
        }

        return dict;
    }
}