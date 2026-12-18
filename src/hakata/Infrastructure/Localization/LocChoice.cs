namespace Hakata.Infrastructure;

/// <summary>A dropdown/picker choice whose <see cref="Label"/> updates dynamically with <see cref="Loc.Instance"/>, or displays a fixed label without subscribing.</summary>
public class LocChoice : Observable
{
    readonly string? labelKey;
    readonly string? fixedLabel;

    public LocChoice(string? labelKey, string? fixedLabel = null)
    {
        this.labelKey = labelKey;
        this.fixedLabel = fixedLabel;
        if (labelKey is not null)
            Loc.BindProperties(this, nameof(Label));
    }

    public string Label => labelKey is not null ? Loc.T(labelKey) : fixedLabel ?? "";

    public override string ToString() => Label;
}

/// <summary>Typed <see cref="LocChoice"/> carrying a strongly-typed enum or key value.</summary>
public class LocChoice<T> : LocChoice
{
    public LocChoice(T value, string? labelKey, string? fixedLabel = null) : base(labelKey, fixedLabel)
    {
        Value = value;
    }

    public T Value { get; }
}
