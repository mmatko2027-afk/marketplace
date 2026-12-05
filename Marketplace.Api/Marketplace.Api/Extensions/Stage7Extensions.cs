using System.Text.Json.Serialization;
using Marketplace.Api.Controllers;
using Marketplace.Api.Security;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
namespace Marketplace.Api.Extensions;

public static class Stage7Extensions
{
    public static WebApplicationBuilder AddStage7Security(this WebApplicationBuilder builder)
    {
        // 1. Обмеження розміру запитів (1 MB для JSON API, 5 MB для завантаження файлів у FormOptions)
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = 1 * 1024 * 1024;
        });

        builder.Services.Configure<FormOptions>(options =>
        {
            options.MultipartBodyLengthLimit = 5 * 1024 * 1024;
            options.ValueLengthLimit = 64 * 1024;
        });

        // 2. Захист від mass assignment (відхиляти невідомі поля JSON з 400 Bad Request) + перевірка magic bytes файлів
        builder.Services.AddScoped<ImageSignatureValidationFilter>();
        builder.Services.Configure<MvcOptions>(options =>
        {
            options.Filters.AddService<ImageSignatureValidationFilter>();
        });

        builder.Services.Configure<JsonOptions>(options =>
        {
            options.JsonSerializerOptions.UnmappedMemberHandling =
                JsonUnmappedMemberHandling.Disallow;
        });

        // 3. Безпечна обробка помилок без витоку внутрішніх деталей
        builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
        builder.Services.Configure<ProblemDetailsOptions>(options =>
        {
            options.CustomizeProblemDetails = ctx =>
            {
                ctx.ProblemDetails.Extensions.Remove("exception");
                ctx.ProblemDetails.Extensions.Remove("stackTrace");
            };
        });

        // 4. Зовнішня автентифікація Google OAuth (Authorization Code + PKCE)
        var googleClientId = builder.Configuration["Authentication:Google:ClientId"];
        var googleClientSecret = builder.Configuration["Authentication:Google:ClientSecret"];

        if (!string.IsNullOrWhiteSpace(googleClientId) &&
            !string.IsNullOrWhiteSpace(googleClientSecret))
        {
            builder.Services.AddAuthentication()
                .AddCookie(GoogleAuthController.ExternalCookieScheme, options =>
                {
                    options.Cookie.Name = "__Host-ClickBack.ExternalAuth";
                    options.Cookie.HttpOnly = true;
                    options.Cookie.IsEssential = true;
                    options.Cookie.SameSite = SameSiteMode.Lax;
                    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                    options.ExpireTimeSpan = TimeSpan.FromMinutes(5);
                })
                .AddGoogle(GoogleDefaults.AuthenticationScheme, options =>
                {
                    options.SignInScheme = GoogleAuthController.ExternalCookieScheme;
                    options.ClientId = googleClientId;
                    options.ClientSecret = googleClientSecret;
                    options.CallbackPath = "/auth/google/callback";
                    options.UsePkce = true;
                    options.SaveTokens = false;

                    options.Scope.Clear();
                    options.Scope.Add("openid");
                    options.Scope.Add("profile");
                    options.Scope.Add("email");

                    options.ClaimActions.MapJsonKey("email_verified", "email_verified");
                    options.CorrelationCookie.HttpOnly = true;
                    options.CorrelationCookie.SameSite = SameSiteMode.Lax;
                    options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
                    options.Events.OnRemoteFailure = context =>
                    {
                        context.Response.Redirect("/auth/google/error");
                        context.HandleResponse();
                        return Task.CompletedTask;
                    };
                });
        }
        // 5. Підтримка ротації Jwt:SecretKey без зупинки активних сесій (через Jwt:PreviousSecretKey)
        var currentJwtKey = builder.Configuration["Jwt:SecretKey"];
        var previousJwtKey = builder.Configuration["Jwt:PreviousSecretKey"];

        if (!string.IsNullOrWhiteSpace(currentJwtKey) &&
            !string.IsNullOrWhiteSpace(previousJwtKey))
        {
            builder.Services.PostConfigure<JwtBearerOptions>(
                JwtBearerDefaults.AuthenticationScheme,
                options =>
                {
                    options.TokenValidationParameters.IssuerSigningKey = null;
                    options.TokenValidationParameters.IssuerSigningKeys =
                    [
                        new SymmetricSecurityKey(Encoding.UTF8.GetBytes(currentJwtKey)),
                        new SymmetricSecurityKey(Encoding.UTF8.GetBytes(previousJwtKey))
                    ];
                });
        }

        return builder;
    }
}