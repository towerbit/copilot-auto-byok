namespace copilot_auto_byok.Models;

public class BasicAuthOptions
{
    public const string SectionName = "BasicAuth";

    public bool Enabled { get; set; } = true;
    public string Username { get; set; } = "admin";
    public string Password { get; set; } = "CHANGE_ME";
}
