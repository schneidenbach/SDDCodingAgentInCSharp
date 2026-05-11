internal sealed class PlanQuestionSet
{
    public List<PlanQuestion> Questions { get; set; } = [];
}

internal sealed class PlanQuestion
{
    public string Id { get; set; } = string.Empty;

    public string Question { get; set; } = string.Empty;
}

internal sealed record PlanAnswer(string Question, string Answer);
