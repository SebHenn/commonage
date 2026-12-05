using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Commonage.Web.Forms;

/// <summary>What the confirm step shows, and sends again once it is confirmed.</summary>
public record ConfirmStep(string Question, string Action, string CancelAddress, IReadOnlyList<KeyValuePair<string, string>> Fields);

/// <summary>
/// A form with <c>data-confirm</c> asks before it is sent, for what cannot be undone. With JavaScript, site.js asks in a dialog
/// and then sends <c>confirmed</c> along. Without it, the server asks: <see cref="ConfirmationFilter"/> answers the first
/// post with a page that holds the same question, and only a post with <c>confirmed</c> reaches the handler.
/// </summary>
public static class Confirmation
{
    public const string QuestionField = "confirm-question";
    public const string ConfirmedField = "confirmed";
}

/// <summary>Hands the question of a <c>data-confirm</c> form to the server, with the form.</summary>
[HtmlTargetElement("form", Attributes = "data-confirm")]
public class ConfirmFormTagHelper : TagHelper
{
    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (output.Attributes["data-confirm"]?.Value?.ToString() is not { Length: > 0 } question)
            return;
        var field = new TagBuilder("input") { TagRenderMode = TagRenderMode.SelfClosing };
        field.Attributes["type"] = "hidden";
        field.Attributes["name"] = Confirmation.QuestionField;
        field.Attributes["value"] = System.Net.WebUtility.HtmlDecode(question);
        output.PostContent.AppendHtml(field);
    }
}

/// <summary>Stops a post from a <c>data-confirm</c> form under /Admin until it comes back confirmed. See <see cref="Confirmation"/>.</summary>
public class ConfirmationFilter : IAsyncPageFilter
{
    public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

    public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (HttpMethods.IsPost(request.Method) && request.HasFormContentType && request.Path.StartsWithSegments("/Admin"))
        {
            var form = await request.ReadFormAsync();
            if (form.TryGetValue(Confirmation.QuestionField, out var question) && !form[Confirmation.ConfirmedField].Contains("true"))
            {
                var fields = form
                    .Where(f => f.Key is not Confirmation.QuestionField and not Confirmation.ConfirmedField)
                    .SelectMany(f => f.Value.Select(value => new KeyValuePair<string, string>(f.Key, value ?? "")))
                    .ToList();
                var step = new ConfirmStep(question.ToString(), request.Path + request.QueryString, request.Path, fields);
                var provider = context.HttpContext.RequestServices.GetRequiredService<IModelMetadataProvider>();
                context.Result = new ViewResult
                {
                    ViewName = "/Pages/Admin/_Confirm.cshtml",
                    ViewData = new ViewDataDictionary<ConfirmStep>(provider, new ModelStateDictionary()) { Model = step },
                };
                return;
            }
        }
        await next();
    }
}
