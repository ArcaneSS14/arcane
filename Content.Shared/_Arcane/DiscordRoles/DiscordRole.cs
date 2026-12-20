namespace Content.Shared._Arcane.DiscordRoles;

/// <summary>
///     Discord roles that may be used by game systems.
/// </summary>
public enum DiscordRole : byte
{
    SponsorTier1,
    SponsorTier2,
    AdminBenefit,
    ArtLead,
    UnlockRoles,
    SponsorTier3,
}

public static class DiscordRoleAccess
{
    public static int SponsorLevel(this DiscordRole role) => role switch
    {
        DiscordRole.SponsorTier1 => 1,
        DiscordRole.SponsorTier2 => 2,
        DiscordRole.SponsorTier3 => 3,
        _ => 0,
    };

    public static bool Grants(this DiscordRole held, DiscordRole required)
    {
        var minimum = required.SponsorLevel();
        return held == required || minimum > 0 && held.SponsorLevel() >= minimum;
    }

    public static bool Grants(this HashSet<DiscordRole> roles, DiscordRole required)
    {
        foreach (var role in roles)
        {
            if (role.Grants(required))
                return true;
        }

        return false;
    }
}

public static class DiscordRoleConstants
{
    public const string UpdatedNotificationChannel = "arcane_discord_roles_updated";
}
