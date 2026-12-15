using System.Text.RegularExpressions;
namespace Domain;

public sealed record PersonNameInput(string? FirstName,string? LastName,string? Patronymic=null);
public static class PersonNameRules
{
    public static PersonNameInput Normalize(PersonNameInput value)=>new(
        Part(value.FirstName,"Ім’я",false),Part(value.LastName,"Прізвище",false),Part(value.Patronymic,"По батькові",true));
    private static string? Part(string? raw,string label,bool optional)
    {
        if(string.IsNullOrWhiteSpace(raw)&&optional)return null;
        var value=Regex.Replace((raw??"").Normalize().Trim(),@"\s+"," ");
        if(value.Length is <1 or >80||!value.Any(char.IsLetter)||!Regex.IsMatch(value,@"^[\p{L}\p{M} '\-’ʼ]+$"))
            throw new BusinessException(label+": 1–80 символів; літери, пробіли, апостроф або дефіс.",400);
        return value;
    }
}
