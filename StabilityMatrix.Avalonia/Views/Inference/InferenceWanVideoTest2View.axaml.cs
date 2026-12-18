using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls;

namespace StabilityMatrix.Avalonia.Views.Inference;

[RegisterTransient<InferenceWanVideoTest2View>]
public partial class InferenceWanVideoTest2View : UserControlBase
{
    public InferenceWanVideoTest2View()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
