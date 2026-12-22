using Daybreak.Hooks;
using Daybreak.Hooks.V1;
using Daybreak.MonoMod.V1;
using Daybreak.Rendering.V1;
using JetBrains.Annotations;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.Cil;
using System;
using System.Collections.Generic;
using System.Reflection;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

namespace Daybreak.Rendering.Filters.V1;

file delegate bool ScreenFilterDefinition(
    SpriteBatch sb,
    GraphicsDevice device,
    RenderTarget2D screen,
    RenderTarget2D screenSwap,
    [Omittable] Color color
);

/// <summary>
///     Automatically applies the decorated function as a screen filter during <see cref="FilterManager.EndCapture(RenderTarget2D, RenderTarget2D, RenderTarget2D)"/>.<br/><br/>
/// 
///     <b>Arguments:</b>
///     <list type="bullet">
///         <item>
///             <term>screen</term>
///             <description>
///                 <see cref="RenderTarget2D"/> containing the contents of the screen with all prior filters in the hierarchy applied.
///             </description>
///         </item>
///         <item>
///             <term>screenSwap</term>
///             <description>
///                 Empty* <see cref="RenderTarget2D"/>; final rendering should be drawn to this target if returning <see langword="true"/>.
///             </description>
///         </item>
///         <item>
///             <term>color</term>
///             <description>
///                 Equivalent to <see cref="Main.ColorOfTheSkies"/>, provided as vanilla screen filters pass this into draw calls,
///                 notably the screen itself should not be colored by this value when drawn to <b>screenSwap</b>,
///                 instead should be used for filter specific coloration.<br/>
///             </description>
///         </item>
///     </list>
///
///     Return <see langword="true"/> to swap the targets, should be done if <b>screenSwap</b> has been drawn to before returning.
/// </summary>
/// <param name="priority">
///     Runs only once per capture, before the first visible vanilla filter of
///     this priority or higher and after any below this priority.
/// </param>
[MeansImplicitUse]
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
[HookMetadata(DelegateType = typeof(ScreenFilterDefinition))]
public sealed class ScreenFilterAttribute(EffectPriority priority) : SubscribesToAttribute
{
    /// <inheritdoc />
    public override void Apply(MethodInfo bindingMethod, object? instance)
    {
        var method = HookSubscriber.BuildWrapper<ScreenFilterDefinition>(bindingMethod, instance);

        ScreenFilterRenderer.FILTERS_BY_PRIORITY.TryAdd(priority, []);
        ScreenFilterRenderer.FILTERS_BY_PRIORITY[priority].Add(method);
    }
}

file static class ScreenFilterRenderer
{
    public static readonly Dictionary<EffectPriority, List<ScreenFilterDefinition>> FILTERS_BY_PRIORITY = [];

    [OnLoad(Side = ModSide.Client)]
    private static void Load()
    {
        IL_FilterManager.EndCapture_RenderTarget2D_RenderTarget2D_RenderTarget2D_Vector2_Vector2_Vector2 += EndCapture_ScreenFilters;
    }

    [ModSystemHooks.RequiresScreenTarget]
    private static bool RequiresScreenTarget() => true;

    // TODO: See if this edit plays nicely stacked.
    private static void EndCapture_ScreenFilters(ILContext il)
    {
        var c = new ILCursor(il);

        var nextPriority = c.AddVariable<EffectPriority>();

        var tIndex = VariableIndex.Invalid;
        var t2Index = VariableIndex.Invalid;

        var filterIndex = VariableIndex.Invalid;

        var sceneSizeIndex = ParameterIndex.Invalid;
        var sceneOffsetIndex = ParameterIndex.Invalid;

        c.GotoNext(
            MoveType.After,
            i => i.MatchLdloca(out t2Index),
            i => i.MatchLdloca(out tIndex),
            i => i.MatchCall(typeof(Utils), nameof(Utils.Swap))
        );

        c.GotoNext(
            MoveType.After,
            i => i.MatchLdnull(),
            i => i.MatchStloc(out filterIndex)
        );

        c.EmitLdcI4((int)EffectPriority.VeryLow);
        c.EmitStloc(nextPriority);

        c.GotoNext(
            MoveType.After,
            i => i.MatchLdarg(out sceneSizeIndex),
            i => i.MatchLdarg(out sceneOffsetIndex),
            i => i.MatchCallvirt<Filter>(nameof(Filter.Apply))
        );

        // Jump to after when the next filter is queued.
        c.GotoNext(MoveType.After, i => i.MatchStloc(filterIndex));

        c.EmitLdloca((int)tIndex);
        c.EmitLdloca((int)t2Index);
        c.EmitLdloca(nextPriority);
        c.EmitLdloc((int)filterIndex);
        c.EmitStaticDelegateUnsafe(static (ref RenderTarget2D target, ref RenderTarget2D target2, ref EffectPriority next, Filter filter) =>
            {
                ApplyFiltersToPriority(ref target, ref target2, ref next, filter.Priority);
            }
        );

        // Apply vanilla filters before final Daybreak filters.
        c.GotoNext(
            MoveType.Before,
            i => i.MatchCall(typeof(SystemLoader), nameof(SystemLoader.RequiresScreenTarget))
        );

        c.MoveAfterLabels();

        c.EmitLdloca((int)tIndex);
        c.EmitLdloca((int)t2Index);

        c.EmitLdloca(nextPriority);
        c.EmitLdloca((int)filterIndex);
        c.EmitLdarg((int)sceneSizeIndex);
        c.EmitLdarg((int)sceneOffsetIndex);
        c.EmitDelegate(ApplyRemainingFilters);
    }

    private static void ApplyFiltersToPriority(
        ref RenderTarget2D target,
        ref RenderTarget2D target2,
        ref EffectPriority next,
        EffectPriority through
    )
    {
        if (ModLoader.isLoading || next > through)
        {
            return;
        }

        var color = Main.ColorOfTheSkies;
        var sb = Main.spriteBatch;
        var device = Graphics.Device;

        for (; next <= through; next++)
        {
            if (!FILTERS_BY_PRIORITY.TryGetValue(next, out var filters))
            {
                continue;
            }

            foreach (var filter in filters)
            {
                if (filter(sb, device, target, target2, color))
                {
                    Utils.Swap(ref target2, ref target);
                }
            }
        }
    }

    private static void ApplyRemainingFilters(
        ref RenderTarget2D target,
        ref RenderTarget2D target2,
        ref EffectPriority next,
        ref Filter? pending,
        Vector2 sceneSize,
        Vector2 sceneOffset)
    {
        if (ModLoader.isLoading || next > EffectPriority.VeryHigh)
        {
            return;
        }

        if (pending is not null)
        {
            var device = Graphics.Device;
            device.SetRenderTarget(target2);
            device.Clear(Color.Transparent);

            var sb = Main.spriteBatch;
            sb.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend);
            {
                pending.Apply(target.Size(), sceneSize, sceneOffset);
                sb.Draw(target, Vector2.Zero, device.Viewport.Bounds, Main.ColorOfTheSkies);
            }
            sb.End();

            Utils.Swap(ref target2, ref target);
            pending = null;
        }

        ApplyFiltersToPriority(ref target, ref target2, ref next, EffectPriority.VeryHigh);
    }
}
