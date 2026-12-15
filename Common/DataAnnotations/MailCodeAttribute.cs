using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using OpenShock.Common.DataAnnotations.Interfaces;
using OpenShock.Common.Utils;

namespace OpenShock.Common.DataAnnotations;

/// <summary>
/// An attribute used to validate whether a value has the shape of a mailed code, see <see cref="MailCode"/>.
/// It says nothing about whether the code is the right one.
/// </summary>
/// <remarks>
/// Inherits from <see cref="ValidationAttribute"/>.
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class MailCodeAttribute : ValidationAttribute, IParameterAttribute
{
    private const string ErrMsgCannotBeNull = "Code cannot be null";
    private const string ErrMsgMustBeString = "Code must be a string";
    private const string ErrMsgMalformed = "Code must be two groups of four letters or digits, like " + MailCode.Example;

    /// <inheritdoc/>
    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null) return new ValidationResult(ErrMsgCannotBeNull);

        if (value is not string code) return new ValidationResult(ErrMsgMustBeString);

        return MailCode.TryNormalize(code, out _) ? ValidationResult.Success : new ValidationResult(ErrMsgMalformed);
    }

    /// <inheritdoc/>
    public void Apply(OpenApiSchema schema)
    {
        schema.Pattern = MailCode.InputPattern;
        schema.Examples = [JsonValue.Create(MailCode.Example)];
    }

    /// <inheritdoc/>
    public void Apply(OpenApiParameter parameter)
    {
        if (parameter.Schema is OpenApiSchema schema) Apply(schema);
    }
}
