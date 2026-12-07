using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace Rewind.Editing;

/// <summary>
/// One step of a clip's colour grade in the preview, evaluating the same formulas as <see cref="ColorGrade"/>
/// (which bakes them into the export's lookup table). A clip uses two: <see cref="Step.Filter"/> on the picture and
/// <see cref="Step.Correction"/> (manual values and the vignette) around it.
/// </summary>
public sealed class GradeEffect : ShaderEffect
{
    public enum Step { Filter, Correction }

    private static readonly PixelShader Shader = new()
    {
        UriSource = new Uri("pack://application:,,,/Rewind;component/Assets/Shaders/Grade.ps"),
    };

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(GradeEffect), 0);
    private static readonly DependencyProperty[] Constants = Enumerable.Range(0, 4)
        .Select(i => DependencyProperty.Register($"C{i}", typeof(Point4D), typeof(GradeEffect),
            new UIPropertyMetadata(new Point4D(0, 0, 0, 0), PixelShaderConstantCallback(i))))
        .ToArray();

    private readonly Step _step;
    private double _aspect = 16.0 / 9;

    public GradeEffect(Step step)
    {
        _step = step;
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        foreach (var c in Constants) UpdateShaderValue(c);
    }

    public Brush Input { get => (Brush)GetValue(InputProperty); set => SetValue(InputProperty, value); }

    public double Aspect
    {
        get => _aspect;
        set
        {
            _aspect = value;
            if (Settings is { } c) Apply(c);
        }
    }

    public ColorSettings? Settings { get; private set; }

    /// <summary>Whether this step changes anything for <paramref name="c"/>.</summary>
    public static bool Needed(Step step, ColorSettings c) => step == Step.Filter
        ? Catalog.Filter(c.Filter) is not null && c.FilterAmount > 0
        : c.Brightness != 0 || c.Contrast != 0 || c.Saturation != 0 || c.Temperature != 0 || c.Tint != 0
          || c.Highlights != 0 || c.Shadows != 0 || c.Fade != 0 || ColorGrade.Vignette(c) > 0;

    public void Set(ColorSettings c)
    {
        if (Equals(Settings, c)) return;
        Settings = c;
        Apply(c);
    }

    private void Apply(ColorSettings c)
    {
        GradeParams p;
        double amount, vignette;
        if (_step == Step.Filter)
        {
            p = Catalog.Filter(c.Filter)?.Grade ?? default;
            amount = Catalog.Filter(c.Filter) is null ? 0 : Math.Clamp(c.FilterAmount, 0, 1);
            vignette = 0;
        }
        else
        {
            p = new GradeParams(c.Brightness, c.Contrast, c.Saturation, c.Temperature, c.Tint, c.Highlights, c.Shadows, c.Fade);
            amount = 1;
            vignette = ColorGrade.Vignette(c);
        }
        SetValue(Constants[0], new Point4D(p.Brightness, p.Contrast, p.Saturation, p.Temperature));
        SetValue(Constants[1], new Point4D(p.Tint, p.Highlights, p.Shadows, p.Fade));
        SetValue(Constants[2], new Point4D(p.Mono, p.Sepia, p.ShadowTone, p.HighlightTone));
        SetValue(Constants[3], new Point4D(amount, vignette, _aspect, 0));
    }
}

/// <summary>Effects over the whole preview picture: colour split, grain, vignette and flash.</summary>
public sealed class StageFxEffect : ShaderEffect
{
    private static readonly PixelShader Shader = new()
    {
        UriSource = new Uri("pack://application:,,,/Rewind;component/Assets/Shaders/StageFx.ps"),
    };

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(StageFxEffect), 0);
    public static readonly DependencyProperty ShiftProperty = Constant(nameof(Shift), 0);
    public static readonly DependencyProperty GrainProperty = Constant(nameof(Grain), 1);
    public static readonly DependencyProperty SeedProperty = Constant(nameof(Seed), 2);
    public static readonly DependencyProperty VignetteProperty = Constant(nameof(Vignette), 3);
    public static readonly DependencyProperty AspectProperty = Constant(nameof(Aspect), 4, 16.0 / 9);
    public static readonly DependencyProperty FlashProperty = Constant(nameof(Flash), 5);
    public static readonly DependencyProperty MonoProperty = Constant(nameof(Mono), 6);
    public static readonly DependencyProperty DimProperty = Constant(nameof(Dim), 7);
    public static readonly DependencyProperty InvertProperty = Constant(nameof(Invert), 8);

    private static DependencyProperty Constant(string name, int register, double value = 0) =>
        DependencyProperty.Register(name, typeof(double), typeof(StageFxEffect),
            new UIPropertyMetadata(value, PixelShaderConstantCallback(register)));

    public StageFxEffect()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(ShiftProperty);
        UpdateShaderValue(GrainProperty);
        UpdateShaderValue(SeedProperty);
        UpdateShaderValue(VignetteProperty);
        UpdateShaderValue(AspectProperty);
        UpdateShaderValue(FlashProperty);
        UpdateShaderValue(MonoProperty);
        UpdateShaderValue(DimProperty);
        UpdateShaderValue(InvertProperty);
    }

    public Brush Input { get => (Brush)GetValue(InputProperty); set => SetValue(InputProperty, value); }
    public double Shift { get => (double)GetValue(ShiftProperty); set => SetValue(ShiftProperty, value); }
    public double Grain { get => (double)GetValue(GrainProperty); set => SetValue(GrainProperty, value); }
    public double Seed { get => (double)GetValue(SeedProperty); set => SetValue(SeedProperty, value); }
    public double Vignette { get => (double)GetValue(VignetteProperty); set => SetValue(VignetteProperty, value); }
    public double Aspect { get => (double)GetValue(AspectProperty); set => SetValue(AspectProperty, value); }
    public double Flash { get => (double)GetValue(FlashProperty); set => SetValue(FlashProperty, value); }
    public double Mono { get => (double)GetValue(MonoProperty); set => SetValue(MonoProperty, value); }
    public double Dim { get => (double)GetValue(DimProperty); set => SetValue(DimProperty, value); }
    public double Invert { get => (double)GetValue(InvertProperty); set => SetValue(InvertProperty, value); }
}
