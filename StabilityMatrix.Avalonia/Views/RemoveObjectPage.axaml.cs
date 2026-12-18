using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls;

namespace StabilityMatrix.Avalonia.Views;

[RegisterSingleton<RemoveObjectPage>]
public partial class RemoveObjectPage : UserControlBase
{
    public RemoveObjectPage()
    {
        InitializeComponent();
    }
}
