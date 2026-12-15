using System.Text.RegularExpressions;

namespace Domain;

public sealed record ZoneInput(string Name, string Address, string District, string Description,
    double Latitude, double Longitude, bool IsCovered, bool IsActive = true, decimal HourlyRate = 0, int CityId = 1, decimal? MonthlyRate = null, bool HasEntryCamera = false, bool HasArrivalPocket = true);
public sealed record SpotInput(string Number, string TypeCode, bool IsActive = true);
public sealed record SensorInput(string SerialNumber, bool IsSimulated = true, bool IsEnabled = true);

public static class CatalogRules
{
    private static string Text(string? value, string label, int max)
    {
        var result = value?.Trim() ?? "";
        if (result.Length == 0 || result.Length > max)
            throw new BusinessException($"{label}: потрібно від 1 до {max} символів.", 400);
        return result;
    }

    public static ZoneInput Normalize(ZoneInput value)
    {
        if (!double.IsFinite(value.Latitude) || !double.IsFinite(value.Longitude) ||
            value.Latitude is < -90 or > 90 || value.Longitude is < -180 or > 180)
            throw new BusinessException("Вкажіть коректні широту та довготу.", 400);
        if(value.IsActive&&!value.HasArrivalPocket)throw new BusinessException("Для активної парковки RUSH потрібна облаштована зона безпечного заїзду та очікування.",400);
        ValidateRate(value.HourlyRate);
        if (value.CityId <= 0 || value.MonthlyRate is < 0 or > 100000 ||
            (value.MonthlyRate.HasValue && decimal.Round(value.MonthlyRate.Value, 2) != value.MonthlyRate.Value))
            throw new BusinessException("Перевірте місто та місячну вартість.", 400);
        return value with
        {
            Name = Text(value.Name, "Назва", 120),
            Address = Text(value.Address, "Адреса", 200),
            District = Text(value.District, "Район", 80),
            Description = Text(value.Description, "Опис в’їзду", 300)
        };
    }

    public static SpotInput Normalize(SpotInput value)
    {
        var number = Text(value.Number, "Номер місця", 10).ToUpperInvariant();
        if (!Regex.IsMatch(number, "^[A-Z0-9-]{1,10}$"))
            throw new BusinessException("Номер місця: латинські літери, цифри або дефіс.", 400);
        if (value.TypeCode is not ("Standard" or "Charging" or "Accessible"))
            throw new BusinessException("Оберіть відомий тип місця.", 400);
        return value with { Number = number };
    }

    public static SensorInput Normalize(SensorInput value)
    {
        var serial = Text(value.SerialNumber, "Серійний номер", 40).ToUpperInvariant();
        if (!Regex.IsMatch(serial, "^[A-Z0-9-]{1,40}$"))
            throw new BusinessException("Серійний номер: латинські літери, цифри або дефіс.", 400);
        return value with { SerialNumber = serial };
    }

    public static void ValidateRate(decimal rate)
    {
        if (rate is < 0 or > 10000 || decimal.Round(rate, 2) != rate)
            throw new BusinessException("Тариф: від 0 до 10000 грн, до двох знаків після коми.", 400);
    }
}
