using ConsoleModePro.Models;

namespace ConsoleModePro.UI;

public static class ControllerGlyphFormatter
{
    public static string FormatButton(string role, ControllerGlyphStyle style)
    {
        bool ps = style == ControllerGlyphStyle.PlayStation;
        return role switch
        {
            "Confirm" => ps ? "Cross" : "A",
            "Back" => ps ? "Circle" : "B",
            "Launch" => ps ? "Triangle" : "Y",
            "PrevNextSection" => ps ? "L1 / R1" : "LB / RB",
            _ => role
        };
    }

    public static string FormatChordPreset(OverlayChordPreset preset, ControllerGlyphStyle style)
    {
        bool ps = style == ControllerGlyphStyle.PlayStation;
        return preset switch
        {
            OverlayChordPreset.BumperBack => ps ? "L1+R1+Create" : "LB+RB+Back",
            OverlayChordPreset.BumperStart => ps ? "L1+R1+Options" : "LB+RB+Start",
            OverlayChordPreset.TriggerBack => ps ? "L2+R2+Create" : "LT+RT+Back",
            OverlayChordPreset.GuideConfirm => ps ? "PS+Cross" : "Guide+A",
            _ => ps ? "PS+Cross / L1+R1+Create" : "Guide+A / LB+RB+Back"
        };
    }

    public static string FormatHintBar(ControllerGlyphStyle style, OverlayChordPreset preset)
    {
        string confirm = FormatButton("Confirm", style);
        string back = FormatButton("Back", style);
        string launch = FormatButton("Launch", style);
        string panes = FormatButton("PrevNextSection", style);
        string menu = FormatChordPreset(preset, style);
        return $"D-Pad Move  •  {confirm} Select  •  {back} Back  •  {panes} Pane  •  {launch} Launch  •  Menu: {menu}";
    }
}
