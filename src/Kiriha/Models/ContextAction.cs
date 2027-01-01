using Kiriha.Services;

namespace Kiriha.Models;

public enum ActionScope { Tab }

public sealed record ContextAction(string Id, string TitleKey, string CategoryKey, ActionScope Scope)
{
    public string Title => LocalizationService.Text(TitleKey);

    public string Category => LocalizationService.Text(CategoryKey);
}
