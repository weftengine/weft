using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Textures;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;
using Sdl = Weft.Native.Sdl;

namespace Weft.UI;

/// <summary>
/// Owns all <see cref="ArHost"/> native callbacks invoked by RmlUi C++. Every entry point carries an explicit
/// exception firewall so no managed exception can ever unwind across native frames under CoreCLR or NativeAOT.
/// </summary>
internal static unsafe class UiNativeHost
{
    public static ArHost BuildHost() => new()
    {
        Size = (uint)sizeof(ArHost),
        CompileGeometry = &HostCompileGeometry,
        RenderGeometry = &HostRenderGeometry,
        ReleaseGeometry = &HostReleaseGeometry,
        LoadTexture = &HostLoadTexture,
        GenerateTexture = &HostGenerateTexture,
        ReleaseTexture = &HostReleaseTexture,
        EnableScissor = &HostEnableScissor,
        SetScissor = &HostSetScissor,
        SetTransform = &HostSetTransform,
        GetElapsedTime = &HostElapsedTime,
        Log = &HostLog,
        SetMouseCursor = &HostSetMouseCursor,
        SetClipboardText = &HostSetClipboard,
        GetClipboardText = &HostGetClipboard,
        ReadFile = &HostReadFile,
        OnEvent = &HostOnEvent,
        LoadInlineScript = &HostLoadInlineScript,
        LoadExternalScript = &HostLoadExternalScript,
        CompileInlineHandler = &HostCompileInlineHandler,
        DocumentClosed = &HostDocumentClosed,
        CurrentWriter = &HostCurrentWriter,
        SetWriter = &HostSetWriter,
        CanRead = &HostCanRead,
        DataGet = &HostDataGet,
        DataSet = &HostDataSet,
        DataSize = &HostDataSize,
        DataChild = &HostDataChild,
        DataEvent = &HostDataEvent,
        EnableClipMask = &HostEnableClipMask,
        RenderToClipMask = &HostRenderToClipMask,
        PushLayer = &HostPushLayer,
        CompositeLayers = &HostCompositeLayers,
        PopLayer = &HostPopLayer,
        SaveLayerAsTexture = &HostSaveLayerAsTexture,
        SaveLayerAsMaskImage = &HostSaveLayerAsMaskImage,
        CompileFilter = &HostCompileFilter,
        ReleaseFilter = &HostReleaseFilter,
        CompileShader = &HostCompileShader,
        RenderShader = &HostRenderShader,
        ReleaseShader = &HostReleaseShader,
    };

    private static bool PlatformHostReady() => Platform.PlatformHost.IsInitialized;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong HostCompileGeometry(void* user, ArVertex* vertices, int vertexCount, int* indices, int indexCount)
    {
        UiSystem? ui = UiSystem.s_active;
        if (ui is null)
        {
            return 0;
        }

        try
        {
            return ui._renderer is { } renderer
                ? renderer.CompileGeometry(new ReadOnlySpan<ArVertex>(vertices, vertexCount), new ReadOnlySpan<int>(indices, indexCount))
                : ui._fakeHandles++;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"compiling geometry failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostRenderGeometry(void* user, ulong geometry, float x, float y, ulong texture)
    {
        try
        {
            UiSystem.s_active?._renderer?.RenderGeometry(geometry, x, y, texture);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"rendering geometry failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostReleaseGeometry(void* user, ulong geometry)
    {
        try
        {
            UiSystem.s_active?._renderer?.ReleaseGeometry(geometry);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"releasing geometry failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong HostLoadTexture(void* user, byte* source, int* width, int* height)
    {
        UiSystem? ui = UiSystem.s_active;
        if (ui is null)
        {
            return 0;
        }

        try
        {
            string path = Utf8.FromPointer(source) ?? "";
            if (!ui.CanCallerRead(path))
            {
                return 0;
            }

            TextureData image = ui._content.LoadTexture(path, srgb: false, new TextureCaps(false, false), sampler: null, mipmaps: false);
            *width = image.Width;
            *height = image.Height;
            return ui._renderer is { } renderer ? renderer.CreateTexture(image.Mips[0], image.Width, image.Height, premultiplied: false) : ui._fakeHandles++;
        }
        catch (Exception e)
        {
            Log.Warn("UI", $"image does not load: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong HostGenerateTexture(void* user, byte* rgba, int width, int height)
    {
        UiSystem? ui = UiSystem.s_active;
        if (ui is null)
        {
            return 0;
        }

        try
        {
            return ui._renderer is { } renderer ? renderer.CreateTexture(new ReadOnlySpan<byte>(rgba, width * height * 4), width, height, premultiplied: true) : ui._fakeHandles++;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"creating a texture failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostReleaseTexture(void* user, ulong texture)
    {
        try
        {
            UiSystem.s_active?._renderer?.ReleaseTexture(texture);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"releasing texture failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostEnableScissor(void* user, int enable)
    {
        try
        {
            UiSystem.s_active?._renderer?.EnableScissor(enable != 0);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"enabling scissor failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostSetScissor(void* user, int x, int y, int width, int height)
    {
        try
        {
            UiSystem.s_active?._renderer?.SetScissor(x, y, width, height);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"setting scissor failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostSetTransform(void* user, float* matrix)
    {
        try
        {
            UiSystem.s_active?._renderer?.SetTransform(matrix);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"setting transform failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static double HostElapsedTime(void* user)
    {
        try
        {
            return UiSystem.s_active?._time ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostLog(void* user, int type, byte* message)
    {
        try
        {
            string text = Utf8.FromPointer(message) ?? "";
            switch ((ArLogType)type)
            {
                case ArLogType.Error or ArLogType.Assert:
                    Log.Error("RmlUi", text);
                    break;
                case ArLogType.Warning:
                    Log.Warn("RmlUi", text);
                    break;
                case ArLogType.Always or ArLogType.Info:
                    Log.Info("RmlUi", text);
                    break;
                default:
                    Log.Debug("RmlUi", text);
                    break;
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostSetMouseCursor(void* user, byte* name)
    {
        try
        {
            if (UiSystem.s_active is { } ui)
            {
                ui.Cursor = Utf8.FromPointer(name) is { Length: > 0 } cursor ? cursor : "default";
            }
        }
        catch (Exception e)
        {
            Log.Error("UI", $"setting mouse cursor failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostSetClipboard(void* user, byte* text)
    {
        try
        {
            if (UiSystem.s_active is not { } ui)
            {
                return;
            }

            ui._clipboard = Utf8.FromPointer(text) ?? "";
            if (PlatformHostReady())
            {
                Sdl.SDL.SetClipboardText(text);
            }
        }
        catch (Exception e)
        {
            Log.Error("UI", $"setting clipboard failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostGetClipboard(void* user, void* sink)
    {
        try
        {
            if (UiSystem.s_active is not { } ui)
            {
                return;
            }

            string text = ui._clipboard;
            if (PlatformHostReady())
            {
                byte* native = Sdl.SDL.GetClipboardText();
                if (native != null)
                {
                    text = Utf8.FromPointer(native) ?? "";
                    Sdl.SDL.Free(native);
                }
            }

            byte[] bytes = Encoding.UTF8.GetBytes(text);
            fixed (byte* p = bytes)
            {
                Rml.SinkWrite(sink, p, (nuint)bytes.Length);
            }
        }
        catch (Exception e)
        {
            Log.Error("UI", $"reading clipboard failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HostReadFile(void* user, byte* path, void* sink)
    {
        UiSystem? ui = UiSystem.s_active;
        if (ui is null)
        {
            return 0;
        }

        string name = "";
        try
        {
            name = Utf8.FromPointer(path) ?? "";
            if (!ui.CanCallerRead(name))
            {
                return 0;
            }

            if (VfsPath.TryParse(name.Replace('|', ':'), out string normalized, out _))
            {
                ui._loadingDependencies?.Add(normalized);
            }

            byte[] bytes = ui._files.ReadAllBytes(name);
            fixed (byte* p = bytes)
            {
                Rml.SinkWrite(sink, p, (nuint)bytes.Length);
            }

            return 1;
        }
        catch (Exception e)
        {
            Log.Warn("UI", $"{name} cannot be read: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostOnEvent(void* user, ulong token, ArEvent* native)
    {
        try
        {
            UiSystem.s_active?.Dispatch(token, native);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"dispatching UI event failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostLoadInlineScript(void* user, ulong documentId, ulong document, byte* source, byte* content, int line)
    {
        try
        {
            UiSystem.s_active?.RunInlineScript(documentId, document, Utf8.FromPointer(source) ?? "", Utf8.FromPointer(content) ?? "", line);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"running inline script failed: {e.Message}");
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostLoadExternalScript(void* user, ulong documentId, ulong document, byte* path)
    {
        try
        {
            UiSystem.s_active?.RunExternalScript(documentId, document, Utf8.FromPointer(path) ?? "");
        }
        catch (Exception e)
        {
            Log.Error("UI", $"running external script failed: {e.Message}");
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HostCompileInlineHandler(void* user, ulong documentId, ulong document, ulong token, byte* code, uint writer)
    {
        try
        {
            return UiSystem.s_active is { } ui && ui.CompileInlineHandler(documentId, document, token, Utf8.FromPointer(code) ?? "", writer) ? 1 : 0;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"compiling inline handler failed: {e.Message}");
            return 0;
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint HostCurrentWriter(void* user)
    {
        try
        {
            return UiSystem.s_active?.CurrentWriter() ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint HostSetWriter(void* user, uint writer)
    {
        try
        {
            if (UiSystem.s_active is not { } ui)
            {
                return 0;
            }

            uint previous = ui.CurrentWriter();
            _ = ScriptCaller.Enter(writer == 0 ? null : ui.WriterOf(writer) ?? UiSystem.s_nobody);
            return previous;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HostCanRead(void* user, byte* path)
    {
        try
        {
            return UiSystem.s_active is not { } ui || ui.CanCallerRead(Utf8.FromPointer(path) ?? "") ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostDocumentClosed(void* user, ulong documentId)
    {
        try
        {
            UiSystem.s_active?.CloseDocumentScripts(documentId);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"closing document scripts failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HostDataGet(void* user, ulong reference, ArVariant* value)
    {
        try
        {
            return UiSystem.s_active?.GetData(reference, value) ?? 0;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"reading a data model failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HostDataSet(void* user, ulong reference, ArVariant* value)
    {
        try
        {
            return UiSystem.s_active?.SetData(reference, value) ?? 0;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"writing a data model failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HostDataSize(void* user, ulong reference)
    {
        try
        {
            return UiSystem.s_active?.SizeOfData(reference) ?? 0;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"reading a data model failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong HostDataChild(void* user, ulong reference, byte* name, int index, int* kind)
    {
        try
        {
            *kind = 0;
            return UiSystem.s_active?.ChildOfData(reference, name, index, kind) ?? 0;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"reading a data model failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostDataEvent(void* user, ulong token, ArEvent* native, ArVariant* arguments, int count)
    {
        try
        {
            UiSystem.s_active?.DispatchDataEvent(token, native, arguments, count);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"dispatching data model event failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostEnableClipMask(void* user, int enable)
    {
        try
        {
            UiSystem.s_active?._renderer?.EnableClipMask(enable != 0);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"enabling clip mask failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostRenderToClipMask(void* user, int operation, ulong geometry, float x, float y)
    {
        try
        {
            UiSystem.s_active?._renderer?.RenderToClipMask(operation, geometry, x, y);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"rendering to clip mask failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong HostPushLayer(void* user)
    {
        try
        {
            return UiSystem.s_active is { } ui ? ui._renderer?.PushLayer() ?? ui._nextLayer++ : 0;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"pushing layer failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostCompositeLayers(void* user, ulong source, ulong destination, int blendMode, ulong* filters, int filterCount)
    {
        try
        {
            UiSystem.s_active?._renderer?.CompositeLayers(source, destination, blendMode != 0, new ReadOnlySpan<ulong>(filters, filterCount));
        }
        catch (Exception e)
        {
            Log.Error("UI", $"compositing layers failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostPopLayer(void* user)
    {
        try
        {
            UiSystem.s_active?._renderer?.PopLayer();
        }
        catch (Exception e)
        {
            Log.Error("UI", $"popping layer failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong HostSaveLayerAsTexture(void* user)
    {
        try
        {
            return UiSystem.s_active?._renderer?.SaveLayerAsTexture() ?? 0;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"creating a texture failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong HostSaveLayerAsMaskImage(void* user)
    {
        try
        {
            return UiSystem.s_active?._renderer?.SaveLayerAsMaskImage() ?? 0;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"saving layer as mask image failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong HostCompileFilter(void* user, ArFilterDesc* desc)
    {
        try
        {
            if (UiSystem.s_active is not { } ui)
            {
                return 0;
            }

            var kind = (ArFilterKind)desc->Kind;
            float[] matrix = new float[20];
            for (int i = 0; i < 20; i++)
            {
                matrix[i] = desc->Matrix[i];
            }

            var color = new Vector4(desc->Color[0], desc->Color[1], desc->Color[2], desc->Color[3]) / 255f;
            return ui.AddFilter(new UiFilter(kind, desc->Sigma, new Vector2(desc->OffsetX, desc->OffsetY), color, matrix));
        }
        catch (Exception e)
        {
            Log.Error("UI", $"compiling filter failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostReleaseFilter(void* user, ulong filter)
    {
        try
        {
            UiSystem.s_active?._filters.Remove(filter);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong HostCompileShader(void* user, ArShaderDesc* desc)
    {
        try
        {
            if (UiSystem.s_active is not { } ui)
            {
                return 0;
            }

            var stops = new (Vector4, float)[desc->StopCount];
            for (int i = 0; i < stops.Length; i++)
            {
                ArColorStop stop = desc->Stops[i];
                stops[i] = (new Vector4(stop.R, stop.G, stop.B, stop.A) / 255f, stop.Position);
            }

            ulong handle = ui._nextEffect++;
            ui._shaders[handle] = new UiShader((ArShaderKind)desc->Kind, new Vector2(desc->P0x, desc->P0y), new Vector2(desc->P1x, desc->P1y),
                new Vector2(desc->CenterX, desc->CenterY), new Vector2(desc->RadiusX, desc->RadiusY), desc->Angle, desc->Repeating != 0, stops);
            return handle;
        }
        catch (Exception e)
        {
            Log.Error("UI", $"compiling shader failed: {e.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostRenderShader(void* user, ulong shader, ulong geometry, float x, float y, ulong texture)
    {
        try
        {
            UiSystem.s_active?._renderer?.RenderShader(shader, geometry, x, y, texture);
        }
        catch (Exception e)
        {
            Log.Error("UI", $"rendering shader failed: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostReleaseShader(void* user, ulong shader)
    {
        try
        {
            UiSystem.s_active?._shaders.Remove(shader);
        }
        catch
        {
        }
    }
}
