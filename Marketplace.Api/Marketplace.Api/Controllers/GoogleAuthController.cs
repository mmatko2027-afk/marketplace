using System.Security.Claims;
using Marketplace.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Marketplace.Api.Controllers;

[ApiController]
[Route("auth/google")]
[AllowAnonymous]
public sealed class GoogleAuthController(
    AuthService authService,
    IAuthenticationSchemeProvider schemeProvider) : ControllerBase
{
    public const string ExternalCookieScheme = "ExternalCookie";

    /// <summary>Перенаправляє браузер на сторінку входу Google (Authorization Code Flow + PKCE).</summary>
    [HttpGet("login")]
    public async Task<IActionResult> Login()
    {
        if (await schemeProvider.GetSchemeAsync(GoogleDefaults.AuthenticationScheme) is null)
        {
            return Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Вхід через Google не налаштовано",
                detail: "Зовнішня автентифікація тимчасово недоступна.");
        }

        var properties = new AuthenticationProperties
        {
            RedirectUri = Url.Action(nameof(Complete))
        };

        return Challenge(properties, GoogleDefaults.AuthenticationScheme);
    }

    /// <summary>Завершує Google OAuth, перевіряє профіль і повертає власні JWT та RefreshToken.</summary>
    [HttpGet("complete")]
    public async Task<IActionResult> Complete()
    {
        var authResult = await HttpContext.AuthenticateAsync(ExternalCookieScheme);
        await HttpContext.SignOutAsync(ExternalCookieScheme);

        if (!authResult.Succeeded || authResult.Principal is null)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Помилка зовнішньої автентифікації",
                detail: "Не вдалося підтвердити вхід через Google.");
        }

        var principal = authResult.Principal;
        var googleId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var email = principal.FindFirstValue(ClaimTypes.Email);
        var name = principal.FindFirstValue(ClaimTypes.Name);
        var emailVerified = string.Equals(
            principal.FindFirstValue("email_verified"),
            "true",
            StringComparison.OrdinalIgnoreCase);

        var outcome = await authService.LoginWithGoogleAsync(
            googleId, email, emailVerified, name);

        return outcome.Status switch
        {
            GoogleLoginStatus.Success when outcome.Auth is not null => Ok(outcome.Auth),
            GoogleLoginStatus.EmailConflict => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Обліковий запис уже існує",
                detail: "Користувач із таким email уже зареєстрований. Увійдіть за email і паролем."),
            _ => Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Некоректний профіль Google",
                detail: "Google не повернув підтверджений email або ідентифікатор акаунта.")
        };
    }

    /// <summary>Повертає контрольовану помилку у разі відмови користувача чи збою OAuth.</summary>
    [HttpGet("error")]
    public IActionResult Error()
    {
        return Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "Вхід через Google скасовано",
            detail: "Зовнішню автентифікацію не завершено.");
    }
}