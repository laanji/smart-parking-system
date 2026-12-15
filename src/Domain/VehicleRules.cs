using System.Text;
namespace Domain;

public static class VehicleRules
{
    public static string Plate(string? value)
    {
        const string cyrillic="АВЕКМНОРСТХІ",latin="ABEKMHOPCTXI";
        var text=(value??"").Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
        var result=new StringBuilder();
        foreach(var c in text)
        {
            if(char.IsWhiteSpace(c)||c=='-')continue;
            var index=cyrillic.IndexOf(c);result.Append(index>=0?latin[index]:c);
        }
        var plate=result.ToString();
        if(plate.Length is <3 or >20||plate.Any(c=>!char.IsAsciiLetterUpper(c)&&!char.IsAsciiDigit(c)))throw new BusinessException("Номер: 3–20 латинських літер і цифр. Пробіли та дефіси прибираються автоматично.",400);
        return plate;
    }
}
