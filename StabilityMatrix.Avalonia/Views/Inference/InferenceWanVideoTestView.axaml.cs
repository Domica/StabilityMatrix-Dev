using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls;

namespace StabilityMatrix.Avalonia.Views.Inference;

[RegisterTransient<InferenceWanVideoTestView>]
public partial class InferenceWanVideoTestView : UserControlBase
{
    public InferenceWanVideoTestView()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
