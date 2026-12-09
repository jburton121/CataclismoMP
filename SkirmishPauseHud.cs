using DigitalSun.Castle.UI;
using TMPro;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CataclismoMP;

internal static class SkirmishPauseHud
{
    private static TimestateVisualsPanelController border;
    private static TimeInfoPanelController panel;
    private static GameObject borderObject;
    private static bool originalBorderActive;
    private static TextMeshProUGUI pauseText;
    private static CanvasGroup pauseCanvas;
    private static bool originalTextEnabled;
    private static float originalTextAlpha, originalCanvasAlpha;

    internal static void Present()
    {
        if (!SkirmishSync.IsGuestPlaying)
            return;

        var show = SkirmishSync.ShowGuestPause;
        if (border == null)
            border = Object.FindFirstObjectByType<TimestateVisualsPanelController>(FindObjectsInactive.Include);
        if (border != null && border.pauseVisuals is { } visuals && visuals != null)
        {
            var target = visuals.gameObject;
            if (borderObject != target)
            {
                borderObject = target;
                originalBorderActive = target.activeSelf;
            }
            if (target.activeSelf != show)
            {
                target.SetActive(show);
                if (show && border.isActiveAndEnabled)
                    border.EnablePauseVisuals(true);
            }
        }

        if (panel == null)
            panel = Object.FindFirstObjectByType<TimeInfoPanelController>();
        var subsection = panel?._timeInfoPlayPauseSubsection;
        if (subsection == null || subsection._pauseText is not { } text || text == null)
            return;
        if (pauseText != text)
        {
            pauseText = text;
            originalTextEnabled = text.enabled;
            originalTextAlpha = text.alpha;
        }
        var canvas = subsection._pauseTextCanvasGroup;
        if (canvas != null && pauseCanvas != canvas)
        {
            pauseCanvas = canvas;
            originalCanvasAlpha = canvas.alpha;
        }
        if (text.enabled != show)
            text.enabled = show;
        if (show)
        {
            if (text.alpha != 1f)
                text.alpha = 1f;
            if (canvas != null && canvas.alpha != 1f)
                canvas.alpha = 1f;
        }
    }

    internal static void Clear()
    {
        if (borderObject != null && borderObject.activeSelf != originalBorderActive)
            borderObject.SetActive(originalBorderActive);
        if (pauseText != null)
        {
            pauseText.alpha = originalTextAlpha;
            pauseText.enabled = originalTextEnabled;
        }
        if (pauseCanvas != null)
            pauseCanvas.alpha = originalCanvasAlpha;
        border = null;
        borderObject = null;
        panel = null;
        pauseText = null;
        pauseCanvas = null;
    }
}
