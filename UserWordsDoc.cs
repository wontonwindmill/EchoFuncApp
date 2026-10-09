public class UserWordsDoc
{
    public string id { get; set; } = default!;
    public string userId { get; set; } = default!;
    public List<string> learnedWords { get; set; } = new();
}
