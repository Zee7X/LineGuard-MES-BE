using FluentValidation;
using LineGuard.Domain;

namespace LineGuard.Application.Contracts;

internal static class Rules
{
    public const int MaxPasswordLength = 128;

    public static IRuleBuilderOptions<T, string> EmployeeId<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty().MaximumLength(32).Matches("^[A-Za-z0-9._-]+$").WithMessage("Employee ID may only contain letters, digits, '.', '_' and '-'.");

    public static IRuleBuilderOptions<T, string> StrongPassword<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty().MinimumLength(10).MaximumLength(MaxPasswordLength)
            .Matches("[A-Za-z]").WithMessage("Password must contain a letter.")
            .Matches("[0-9]").WithMessage("Password must contain a digit.");

    public static IRuleBuilderOptions<T, string?> FreeText<T>(this IRuleBuilder<T, string?> rule, int max) =>
        rule.MaximumLength(max).Must(s => s is null || !s.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t'))
            .WithMessage("Text contains invalid control characters.");
}

public sealed class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        RuleFor(x => x.EmployeeId).EmployeeId();
        RuleFor(x => x.Password).NotEmpty().MaximumLength(Rules.MaxPasswordLength);
        RuleFor(x => x.Shift).IsInEnum();
        RuleFor(x => x.DeviceId).MaximumLength(64);
    }
}

public sealed class RefreshRequestValidator : AbstractValidator<RefreshRequest>
{
    public RefreshRequestValidator()
    {
        RuleFor(x => x.RefreshToken).NotEmpty().MaximumLength(256);
        RuleFor(x => x.DeviceId).MaximumLength(64);
    }
}

public sealed class LogoutRequestValidator : AbstractValidator<LogoutRequest>
{
    public LogoutRequestValidator() => RuleFor(x => x.RefreshToken).NotEmpty().MaximumLength(256);
}

public sealed class VerifySignatureRequestValidator : AbstractValidator<VerifySignatureRequest>
{
    public VerifySignatureRequestValidator()
    {
        RuleFor(x => x.Password).NotEmpty().MaximumLength(Rules.MaxPasswordLength);
        RuleFor(x => x.Purpose).IsInEnum();
        RuleFor(x => x.EmployeeId!).EmployeeId().When(x => x.EmployeeId is not null);
    }
}

public sealed class CreateUserRequestValidator : AbstractValidator<CreateUserRequest>
{
    public CreateUserRequestValidator()
    {
        RuleFor(x => x.EmployeeId).EmployeeId();
        RuleFor(x => x.FullName).NotEmpty().MaximumLength(120);
        RuleFor(x => x.Password).StrongPassword();
        RuleFor(x => x.Role).IsInEnum();
    }
}

public sealed class UpdateUserRequestValidator : AbstractValidator<UpdateUserRequest>
{
    public UpdateUserRequestValidator()
    {
        RuleFor(x => x.FullName).NotEmpty().MaximumLength(120);
        RuleFor(x => x.Role).IsInEnum();
    }
}

public sealed class ResetPasswordRequestValidator : AbstractValidator<ResetPasswordRequest>
{
    public ResetPasswordRequestValidator() => RuleFor(x => x.NewPassword).StrongPassword();
}

public sealed class UpdateThresholdsRequestValidator : AbstractValidator<UpdateThresholdsRequest>
{
    public UpdateThresholdsRequestValidator()
    {
        RuleFor(x => x.MaxTempC).InclusiveBetween(-50, 1500);
        RuleFor(x => x.MaxPressureBar).GreaterThan(0).LessThanOrEqualTo(1000);
        RuleFor(x => x.IdealCycleTimeSec).GreaterThan(0).LessThanOrEqualTo(86400);
        RuleFor(x => x.SignatureToken).NotEmpty().MaximumLength(256);
    }
}

public sealed class CreateBatchRequestValidator : AbstractValidator<CreateBatchRequest>
{
    public CreateBatchRequestValidator()
    {
        RuleFor(x => x.MachineId).NotEmpty();
        RuleFor(x => x.ProductCode).NotEmpty().MaximumLength(32).Matches("^[A-Za-z0-9_-]+$");
        RuleFor(x => x.TargetWeightKg).GreaterThan(0).LessThanOrEqualTo(100_000).PrecisionScale(12, 3, true);
        RuleFor(x => x.TolerancePct).GreaterThan(0).LessThanOrEqualTo(20).PrecisionScale(6, 3, true);
    }
}

public sealed class CaptureWeightRequestValidator : AbstractValidator<CaptureWeightRequest>
{
    public CaptureWeightRequestValidator()
    {
        When(x => x.Override is not null, () =>
        {
            RuleFor(x => x.Override!.SignatureToken).NotEmpty().MaximumLength(256);
            RuleFor(x => x.Override!.Reason).NotEmpty().MinimumLength(10).FreeText(500);
        });
    }
}

public sealed class QcInspectRequestValidator : AbstractValidator<QcInspectRequest>
{
    public QcInspectRequestValidator()
    {
        RuleFor(x => x.PhValue).InclusiveBetween(0, 14).When(x => x.PhValue is not null);
        RuleFor(x => x.MoisturePct).InclusiveBetween(0, 100).When(x => x.MoisturePct is not null);
        RuleFor(x => x.ViscosityCp).InclusiveBetween(0, 10_000_000).When(x => x.ViscosityCp is not null);
        RuleFor(x => x.Decision).IsInEnum().NotEqual(QcDecision.PENDING).WithMessage("Decision must be PASS, HOLD or REJECT.");
        RuleFor(x => x.Notes).FreeText(1000);
        RuleFor(x => x.Notes).NotEmpty().When(x => x.Decision is QcDecision.HOLD or QcDecision.REJECT)
            .WithMessage("Notes are required for HOLD and REJECT decisions.");
        RuleFor(x => x.SignatureToken).NotEmpty().MaximumLength(256);
    }
}

public sealed class ResolveDowntimeRequestValidator : AbstractValidator<ResolveDowntimeRequest>
{
    public ResolveDowntimeRequestValidator()
    {
        RuleFor(x => x.ReasonCategory).IsInEnum();
        RuleFor(x => x.Notes).NotEmpty().MinimumLength(5).FreeText(500);
    }
}

public sealed class AcknowledgeAlertRequestValidator : AbstractValidator<AcknowledgeAlertRequest>
{
    public AcknowledgeAlertRequestValidator() => RuleFor(x => x.Notes).NotEmpty().MinimumLength(3).FreeText(500);
}

public sealed class InjectAnomalyRequestValidator : AbstractValidator<InjectAnomalyRequest>
{
    public InjectAnomalyRequestValidator()
    {
        RuleFor(x => x.MachineId).NotEmpty();
        RuleFor(x => x.Scenario).IsInEnum();
    }
}

public sealed class PlaceLoadRequestValidator : AbstractValidator<PlaceLoadRequest>
{
    public PlaceLoadRequestValidator()
    {
        RuleFor(x => x.MachineId).NotEmpty();
        RuleFor(x => x.WeightKg).GreaterThan(0).LessThanOrEqualTo(100_000).When(x => x.WeightKg is not null);
        RuleFor(x => x).Must(x => x.WeightKg is not null || x.BatchId is not null).WithMessage("Provide weightKg or batchId.");
    }
}

public sealed class AuditQueryValidator : AbstractValidator<AuditQuery>
{
    public AuditQueryValidator()
    {
        RuleFor(x => x.EntityName).MaximumLength(64);
        RuleFor(x => x.EntityId).MaximumLength(64);
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PageSize).InclusiveBetween(1, 200);
    }
}
