using Application.ViewModels.User;
using FluentValidation;

namespace Application.Validation;

public class ResetStaffPasswordValidator : AbstractValidator<ResetStaffPasswordViewModel>
{
    public ResetStaffPasswordValidator() => RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8);
}
