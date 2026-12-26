using System.Globalization;
using System.Resources;

namespace Samwise.Domain.WorkItems;

public static class WorkItemErrors
{
    private static readonly ResourceManager Manager = new(typeof(WorkItemErrors));

    public static string InterruptedPlanning => Manager.GetString(nameof(InterruptedPlanning), CultureInfo.CurrentUICulture)!;
}
