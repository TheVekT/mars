namespace Mars.UI.Models;

public class LanguageModel
{
    public string Name { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    
    public override string ToString()
    {
        return Name;
    }
}
