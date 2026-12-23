using System.ComponentModel.DataAnnotations;

namespace Motorsports.Auth;

public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>Marks the auth cookie Secure. Switch off only for plain-http local development.</summary>
    public bool SecureCookies { get; set; } = true;

    /// <summary>Lifetime of the sign-in when the user ticks "Remember me" (sliding).</summary>
    [Range(1, 365)]
    public int RememberMeDays { get; set; } = 30;

    /// <summary>Lifetime of a normal browser-session sign-in ticket (sliding).</summary>
    public const int SessionTicketDays = 7;
}
