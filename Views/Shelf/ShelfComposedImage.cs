using System;
using Avalonia;
using Avalonia.Media;

namespace Retromind.Views.Shelf;

/// <summary>A bounded, in-memory composition using the same drawing context as cover images.</summary>
internal sealed class ShelfComposedImage(Size size, Action<DrawingContext> draw) : IImage
{
    public Size Size { get; } = size;

    public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
    {
        if (sourceRect.Width <= 0 || sourceRect.Height <= 0 || destRect.Width <= 0 || destRect.Height <= 0)
            return;
        using var clip = context.PushClip(destRect);
        using var transform = context.PushTransform(Matrix.CreateTranslation(-sourceRect.X, -sourceRect.Y) *
            Matrix.CreateScale(destRect.Width / sourceRect.Width, destRect.Height / sourceRect.Height) *
            Matrix.CreateTranslation(destRect.X, destRect.Y));
        draw(context);
    }
}
