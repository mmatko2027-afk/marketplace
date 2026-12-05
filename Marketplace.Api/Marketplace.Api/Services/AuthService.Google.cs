using System.Security.Cryptography;
using Marketplace.Application.DTOs.Auth;
using Marketplace.Domain.Entities;

namespace Marketplace.Api.Services;

public enum GoogleLoginStatus
{
    Success,
    InvalidProfile,
    EmailConflict
}

public sealed record GoogleLoginOutcome(
    GoogleLoginStatus Status,
    AuthResponse? Auth = null);

public partial class AuthService
{
    public async Task<GoogleLoginOutcome> LoginWithGoogleAsync(
        string? googleId,
        string? email,
        bool emailVerified,
        string? name)
    {
        if (string.IsNullOrWhiteSpace(googleId) ||
            string.IsNullOrWhiteSpace(email) ||
            !emailVerified)
        {
            return new GoogleLoginOutcome(GoogleLoginStatus.InvalidProfile);
        }

        var normalizedEmail = email.Trim().ToLowerInvariant();
        var existingByGoogle = await _repository.GetByGoogleIdAsync(googleId.Trim());
        if (existingByGoogle is not null)
        {
            return new GoogleLoginOutcome(
                GoogleLoginStatus.Success,
                await CreateAuthResponseAsync(existingByGoogle));
        }

        // Збіг email без GoogleId -> 409 Conflict (без автоматичного об'єднання)
        var existingByEmail = await _repository.GetByEmailAsync(normalizedEmail);
        if (existingByEmail is not null)
        {
            return new GoogleLoginOutcome(GoogleLoginStatus.EmailConflict);
        }

        var displayName = string.IsNullOrWhiteSpace(name)
            ? normalizedEmail.Split('@')[0]
            : name.Trim();

        var newUser = new User
        {
            Name = displayName,
            Email = normalizedEmail,
            GoogleId = googleId.Trim(),
            Role = "Buyer" // Стандартна роль користувача в ClickBack
        };

        // Генеруємо криптостійкий випадковий пароль і зберігаємо лише хеш
        var randomPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        newUser.PasswordHash = _passwordHasher.HashPassword(newUser, randomPassword);

        var created = await _repository.CreateAsync(newUser);
        if (created is null)
            return new GoogleLoginOutcome(GoogleLoginStatus.EmailConflict);

        return new GoogleLoginOutcome(
            GoogleLoginStatus.Success,
            await CreateAuthResponseAsync(created));
    }
}