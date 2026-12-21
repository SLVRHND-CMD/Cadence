using ConsoleModePro.Models;

namespace ConsoleModePro.Services.Interfaces;

public interface IUpscalerManager
{
    GameUpscalerInspection InspectGame(GameProfile profile);
    DlssSwapPreview PreviewDlssSwap(GameProfile profile, GlobalSettings global);
    UpscalerVerificationReport VerifyGame(GameProfile profile, GlobalSettings global);
    string? ResolveOverrideDllPath(GameProfile profile, GlobalSettings global);
    UpscalerActionResult ApplyToGame(GameProfile profile, GlobalSettings global);
    UpscalerActionResult RestoreGame(GameProfile profile);
}
