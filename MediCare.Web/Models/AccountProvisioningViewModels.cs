using System.ComponentModel.DataAnnotations;
using MediCare.Application.Abstractions;

namespace MediCare.Web.Models;

public sealed class DoctorAccountViewModel
{
    [Required, EmailAddress, StringLength(256)]
    public string Email { get; set; } = string.Empty;

    [Required, StringLength(200)]
    [Display(Name = "Full name")]
    public string FullName { get; set; } = string.Empty;

    [Required]
    public Guid? SpecializationId { get; set; }

    [Required, Range(1, int.MaxValue)]
    public int? AppointmentDurationMinutes { get; set; }

    public IReadOnlyList<SpecializationChoice> Specializations { get; set; } = [];
}

public sealed class StaffAccountViewModel
{
    [Required, EmailAddress, StringLength(256)]
    public string Email { get; set; } = string.Empty;

    [Required, StringLength(200)]
    [Display(Name = "Full name")]
    public string FullName { get; set; } = string.Empty;
}

public sealed class PatientAccountViewModel
{
    [Required, StringLength(32)]
    [Display(Name = "Egyptian mobile number")]
    public string PhoneNumber { get; set; } = string.Empty;

    [Required, StringLength(200)]
    [Display(Name = "Full name")]
    public string FullName { get; set; } = string.Empty;
}

public sealed class PatientRegistrationViewModel
{
    [Required(ErrorMessage = ValidationText.Required), StringLength(32, ErrorMessage = ValidationText.MaxLength)]
    [Display(Name = "Egyptian mobile number")]
    public string PhoneNumber { get; set; } = string.Empty;

    [Required(ErrorMessage = ValidationText.Required), StringLength(200, ErrorMessage = ValidationText.MaxLength)]
    [Display(Name = "Full name")]
    public string FullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Enter your email address. We'll send a code to it to confirm your account.")]
    [EmailAddress(ErrorMessage = "Enter a valid email address, like name@example.com.")]
    [StringLength(256, ErrorMessage = ValidationText.MaxLength)]
    [Display(Name = "Email")]
    public string? Email { get; set; }

    [Required(ErrorMessage = ValidationText.Required), DataType(DataType.Password), MinLength(12, ErrorMessage = ValidationText.MinLength)]
    [Display(Name = "Password")]
    public string Password { get; set; } = string.Empty;

    [Required(ErrorMessage = ValidationText.Required), DataType(DataType.Password), Compare(nameof(Password), ErrorMessage = ValidationText.Compare)]
    [Display(Name = "Confirm password")]
    public string ConfirmPassword { get; set; } = string.Empty;
}

/// <summary>The "Finish your account" page after Google: the name and the mobile number. The email is shown, never posted.</summary>
public sealed class CompleteGoogleAccountViewModel
{
    [Required(ErrorMessage = ValidationText.Required), StringLength(200, ErrorMessage = ValidationText.MaxLength)]
    [Display(Name = "Full name")]
    public string FullName { get; set; } = string.Empty;

    [Required(ErrorMessage = ValidationText.Required), StringLength(32, ErrorMessage = ValidationText.MaxLength)]
    [Display(Name = "Egyptian mobile number")]
    public string PhoneNumber { get; set; } = string.Empty;

    /// <summary>Display only. The account's email always comes from the Google sign-in, not from this field.</summary>
    public string? Email { get; set; }

    public string? ReturnUrl { get; set; }
}

public sealed class AccountCreatedViewModel
{
    /// <summary>After a patient password reset: whether the temporary password was also emailed.</summary>
    public string? EmailNotice { get; init; }

    /// <summary>After a reset whose temporary password was emailed to a confirmed address: the page leaves the password out.</summary>
    public bool PasswordEmailed { get; init; }

    public string FullName { get; init; } = string.Empty;
    public string UserName { get; init; } = string.Empty;
    public string Role { get; init; } = string.Empty;
    public string TemporaryPassword { get; init; } = string.Empty;
}

public sealed class ChangePasswordViewModel
{
    [Required(ErrorMessage = ValidationText.Required), DataType(DataType.Password)]
    [Display(Name = "Temporary password")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = ValidationText.Required), DataType(DataType.Password), MinLength(12, ErrorMessage = ValidationText.MinLength)]
    [Display(Name = "New password")]
    public string NewPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = ValidationText.Required), DataType(DataType.Password), Compare(nameof(NewPassword), ErrorMessage = ValidationText.Compare)]
    [Display(Name = "Confirm new password")]
    public string ConfirmPassword { get; set; } = string.Empty;
}

public sealed class ResetPasswordViewModel
{
    public Guid UserId { get; set; }

    [Required(ErrorMessage = ValidationText.Required)]
    public string Token { get; set; } = string.Empty;

    [Required(ErrorMessage = ValidationText.Required), DataType(DataType.Password), MinLength(12, ErrorMessage = ValidationText.MinLength)]
    [Display(Name = "New password")]
    public string NewPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = ValidationText.Required), DataType(DataType.Password), Compare(nameof(NewPassword), ErrorMessage = ValidationText.Compare)]
    [Display(Name = "Confirm new password")]
    public string ConfirmPassword { get; set; } = string.Empty;

    /// <summary>The link is expired, already used, or was never valid: the page says so and offers a new link.</summary>
    public bool LinkInvalid { get; init; }
}
