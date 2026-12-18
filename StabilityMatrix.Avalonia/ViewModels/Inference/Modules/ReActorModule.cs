using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Extensions;
using StabilityMatrix.Avalonia.Languages;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Models.Inference;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.ViewModels.Dialogs;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;

namespace StabilityMatrix.Avalonia.ViewModels.Inference.Modules;

/// <summary>
/// Applies ReActor face swap to the current primary image using a source (donor) face.
/// Place after Face Detailer in the module stack to swap refined faces.
/// </summary>
[ManagedService]
[RegisterTransient<ReActorModule>]
public partial class ReActorModule : ModuleBase, IValidatableModule
{
    /// <inheritdoc />
    public override bool IsSettingsEnabled => true;

    /// <inheritdoc />
    public override IRelayCommand SettingsCommand => OpenSettingsDialogCommand;

    public ReActorModule(IServiceManager<ViewModelBase> vmFactory)
        : base(vmFactory)
    {
        Title = "ReActor Face Swap";
        AddCards(vmFactory.Get<ReActorCardViewModel>());
    }

    /// <summary>
    /// Makes sure the donor face image is transferred to the ComfyUI input directory.
    /// </summary>
    protected override IEnumerable<ImageSource> GetInputImages()
    {
        if (
            IsEnabled
            && GetCard<ReActorCardViewModel>().SelectImageCardViewModel
                is { ImageSource: { } image, IsImageFileNotFound: false }
        )
        {
            yield return image;
        }
    }

    [RelayCommand]
    private async Task OpenSettingsDialog()
    {
        var gridVm = VmFactory.Get<PropertyGridViewModel>(vm =>
        {
            vm.Title = $"{Title} {Resources.Label_Settings}";
            vm.SelectedObject = Cards.ToArray();
            vm.IncludeCategories = ["Settings"];
        });

        await gridVm.GetDialog().ShowAsync();
    }

    /// <inheritdoc />
    protected override void OnApplyStep(ModuleApplyStepEventArgs e)
    {
        var card = GetCard<ReActorCardViewModel>();

        var sourceImage =
            card.SelectImageCardViewModel.ImageSource
            ?? throw new ValidationException("No source face image selected for ReActor");

        var sourceImageNode = e.Nodes.AddTypedNode(
            new ComfyNodeBuilder.LoadImage
            {
                Name = e.Nodes.GetUniqueName("ReActor_SourceImage"),
                Image = sourceImage.GetHashGuidFileNameCached("Inference"),
            }
        );

        var reactor = e.Nodes.AddTypedNode(
            new ComfyNodeBuilder.ReActorFaceSwap
            {
                Name = e.Nodes.GetUniqueName("ReActorFaceSwap"),
                Enabled = true,
                InputImage = e.Builder.GetPrimaryAsImage(),
                SourceImage = sourceImageNode.Output1,
                SwapModel = card.SwapModel,
                Facedetection = card.Facedetection,
                FaceRestoreModel = card.FaceRestoreModel,
                FaceRestoreVisibility = card.FaceRestoreVisibility,
                CodeformerWeight = card.CodeformerWeight,
                DetectGenderInput = card.DetectGenderInput,
                DetectGenderSource = card.DetectGenderSource,
                InputFacesIndex = card.InputFacesIndex,
                SourceFacesIndex = card.SourceFacesIndex,
                ConsoleLogLevel = card.ConsoleLogLevel,
            }
        );

        // Output 0 is the swapped image - continue the chain with it
        var swapped = reactor.Output1;

        // Optional: the swap only replaces the aligned face patch, so hair stays
        // the original one. Copy the donor hairstyle over in a second pass.
        if (card.TransferHair)
        {
            var hair = e.Nodes.AddTypedNode(
                new ComfyNodeBuilder.ReActorHairTransfer
                {
                    Name = e.Nodes.GetUniqueName("ReActorHairTransfer"),
                    InputImage = swapped,
                    SourceImage = sourceImageNode.Output1,
                    HairStrength = card.HairStrength,
                    HairExpand = card.HairExpand,
                    MaxFitError = card.HairMaxFitError,
                    ColorMatch = card.HairColorMatch,
                    AutoSkip = card.HairAutoSkip,
                    SkipThreshold = card.HairSkipThreshold,
                    InputFacesOrder = card.InputFacesOrder,
                    InputFacesIndex = card.InputFacesIndex,
                    ConsoleLogLevel = card.ConsoleLogLevel,
                }
            );
            swapped = hair.Output1;
        }

        e.Builder.Connections.Primary = swapped;
    }

    public async Task<bool> Validate()
    {
        var card = GetCard<ReActorCardViewModel>();
        if (card.SelectImageCardViewModel.ImageSource is not null)
            return true;

        var dialog = DialogHelper.CreateMarkdownDialog(
            "Please select a source face image for ReActor to continue.",
            "No Source Face Selected"
        );
        await dialog.ShowAsync();
        return false;
    }
}
