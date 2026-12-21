namespace PotionCraftInventorySolver.Core.Simulation;

// One global input scale. Calibration quality is reported by the joint replay tool;
// this constant is never specialised by base, effect, recipe or pulse number.
public static class NcPulseCalibration
{
    public const float Coefficient=.02f;
}
