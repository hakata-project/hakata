namespace Hakata.Controls;

/// <summary>Common contract for picker controls whose popup dropdown can be queried or closed.</summary>
internal interface IDropDownControl
{
    bool IsDropDownOpen { get; set; }
}
