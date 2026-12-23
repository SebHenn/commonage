using System.ComponentModel.DataAnnotations;
using Commonage.Web.Data;
using Commonage.Web.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace Commonage.Web.Pages.Account;

public class LoginModel(SignInManager<IdentityUser> signInManager, CommonageDbContext db, TimeProvider clock, IStringLocalizer<SharedResource> localizer) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter your email address.")]
        [Display(Name = "Email")]
        public string Email { get; set; } = "";

        [Required(ErrorMessage = "Please enter your password.")]
        [DataType(DataType.Password)]
        [Display(Name = "Password")]
        public string Password { get; set; } = "";
    }

    public void OnGet()
    {
    }

    public async Task<IActionResult> OnPostAsync(string? returnUrl)
    {
        if (!ModelState.IsValid)
            return Page();

        var result = await signInManager.PasswordSignInAsync(Input.Email, Input.Password, isPersistent: false, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            if (await signInManager.UserManager.FindByNameAsync(Input.Email) is { } account)
                await StaffProfiles.RecordLoginAsync(db, clock, account.Id, HttpContext.RequestAborted);
            return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl : "/Admin");
        }
        if (result.RequiresTwoFactor)
            return RedirectToPage("LoginTwoFactor", new { returnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null });

        // Only someone who knows the password learns that the account is disabled.
        var disabled = result.IsLockedOut
            && await signInManager.UserManager.FindByNameAsync(Input.Email) is { } user
            && Accounts.IsDisabled(user)
            && await signInManager.UserManager.CheckPasswordAsync(user, Input.Password);
        ModelState.AddModelError(string.Empty,
            disabled ? localizer["This account is disabled. Please ask an admin."]
            // The same words whether or not the address belongs to an account: only an account can be locked.
            : localizer["The email address or password is incorrect, or there were too many failed attempts. Please try again in a few minutes."]);
        return Page();
    }
}
