using System.Reflection;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Graphics;
using Terraria.GameContent;

namespace MobileLauncher.Patches.Compatibility;

internal static class ItemStackFontFallback
{
    internal static void Install(List<IDisposable> hooks)
    {
        var font = typeof(DynamicSpriteFont);
        // Drawing, measurement and word wrapping all use this lookup. Only intercept its miss path.
        hooks.Add(new ILHook(font.GetMethod("GetCharacterData", BindingFlags.NonPublic | BindingFlags.Instance)!, il =>
        {
            var cursor = new ILCursor(il);
            cursor.GotoNext(instruction => instruction.MatchLdfld<DynamicSpriteFont>("_defaultCharacterData"));
            cursor.Remove();
            cursor.Emit(OpCodes.Ldarg_1);
            cursor.EmitDelegate<Func<DynamicSpriteFont, char, DynamicSpriteFont.SpriteCharacterData>>(
                (face, character) => TryFallback(face, character, out var glyph) ? glyph : face.DefaultCharacterData);
        }));
        hooks.Add(new Hook(font.GetMethod(nameof(DynamicSpriteFont.IsCharacterSupported))!,
            (Func<Func<DynamicSpriteFont, char, bool>, DynamicSpriteFont, char, bool>)
            ((original, face, character) => original(face, character) || TryFallback(face, character, out _))));
    }

    private static bool TryFallback(DynamicSpriteFont face, char character, out DynamicSpriteFont.SpriteCharacterData glyph)
    {
        glyph = default;
        return ReferenceEquals(face, FontAssets.ItemStack?.Value) &&
            FontAssets.MouseText?.Value is { } fallback && fallback.SpriteCharacters.TryGetValue(character, out glyph);
    }
}
