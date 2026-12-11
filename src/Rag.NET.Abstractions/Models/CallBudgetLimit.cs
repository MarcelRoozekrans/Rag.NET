namespace Rag.NET.Models;

/// <summary>Which cap of a call budget was reached.</summary>
public enum CallBudgetLimit
{
    /// <summary>The number of chat calls.</summary>
    Calls = 0,

    /// <summary>The number of input and output tokens.</summary>
    Tokens = 1,
}
