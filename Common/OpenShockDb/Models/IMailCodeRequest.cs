namespace OpenShock.Common.OpenShockDb;

/// <summary>A request completed with a code mailed for it (see <c>MailCode</c>).</summary>
public interface IMailCodeRequest
{
    Guid Id { get; }

    /// <summary>Hash of the code last mailed. Replaced, together with a reset of <see cref="FailedAttempts"/>, whenever a new one is mailed.</summary>
    string CodeHash { get; }

    /// <summary>Wrong codes entered since the code was mailed.</summary>
    int FailedAttempts { get; set; }
}
