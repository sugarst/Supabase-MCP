namespace Partner.Domain;

public static class VisibilityPolicy
{
    public static string Select(bool found, string visible) => found ? visible : "not_visible";
}
