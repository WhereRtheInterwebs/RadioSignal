using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace RadioSignalUI.Services;

/// <summary>
/// Coordinates splitter resizing, snap-to-fit layout detection, and dock persistence via JavaScript interop.
/// </summary>
public class WorkbenchLayoutManager : IAsyncDisposable
{
    private const string DecoderDockStorageKey = "dso_decoder_dock_position";

    private readonly IJSRuntime _js;
    private IJSObjectReference? _splitterH2Js;
    private string? _splitterH2BoundId;
    private IJSObjectReference? _splitterV2Js;
    private IJSObjectReference? _snapDetectorJs;
    private bool _snapDetectorInitialized;
    private IJSObjectReference? _wideWatcherJs;
    private bool _wideWatcherInitialized;

    /// <summary>Below this viewport width the decoder can't dock right; the page lays out as dock-bottom.</summary>
    public const int DockRightMinWidthPx = 992;

    public WorkbenchLayoutManager(IJSRuntime js)
    {
        _js = js;
    }

    public async Task<bool?> LoadSavedDockPositionRightAsync()
    {
        try
        {
            var savedDock = await _js.InvokeAsync<string?>("signalChartZoom.getStorageItem", DecoderDockStorageKey);
            if (!string.IsNullOrEmpty(savedDock))
            {
                return string.Equals(savedDock, "right", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(savedDock, "true", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return null;
    }

    public async Task SaveDockPositionAsync(bool dockDecoderRight)
    {
        try
        {
            await _js.InvokeVoidAsync("signalChartZoom.setStorageItem", DecoderDockStorageKey, dockDecoderRight ? "right" : "bottom");
        }
        catch { }
    }

    public async Task AdjustSplittersForBitAnnotationsAsync(bool showBits)
    {
        int targetDecoderHeight = showBits ? 210 : 260;
        int targetEnvelopeMinHeight = showBits ? 250 : 200;

        try
        {
            await _js.InvokeVoidAsync("signalChartZoom.adjustSplittersForBitAnnotations", new
            {
                showBits = showBits,
                decoderHeight = targetDecoderHeight,
                envelopeMinHeight = targetEnvelopeMinHeight,
                deltaY = showBits ? -50 : 50
            });
        }
        catch { }

        await RecheckSnapFitAsync();
    }

    public async Task EnsureSnapDetectorInitializedAsync(ElementReference workbenchRef, object dotNetRef)
    {
        if (_snapDetectorInitialized) return;
        _snapDetectorInitialized = true;
        try
        {
            _snapDetectorJs = await _js.InvokeAsync<IJSObjectReference>(
                "signalChartZoom.initLayoutSnapDetector",
                workbenchRef,
                dotNetRef);
        }
        catch { }
    }

    public async Task EnsureHorizontalSplitterAsync(ElementReference splitterH2Ref, object dotNetRef, bool areBitsShowing)
    {
        // The splitter element can be removed and re-rendered (collapse, snap-fit, sweep mode); bind to the current one
        if (_splitterH2Js != null && _splitterH2BoundId == splitterH2Ref.Id) return;
        if (_splitterH2Js != null)
        {
            _ = _splitterH2Js.DisposeAsync();
            _splitterH2Js = null;
        }
        _splitterH2BoundId = splitterH2Ref.Id;
        try
        {
            int defaultDecoderH = areBitsShowing ? 210 : 260;
            _splitterH2Js = await _js.InvokeAsync<IJSObjectReference>(
                "signalChartZoom.initHorizontalSplitter",
                splitterH2Ref,
                new
                {
                    cssVarName = "--dso-decoder-bottom-height",
                    defaultHeight = defaultDecoderH,
                    minHeight = 200,
                    maxHeight = 600,
                    isBottomTarget = true,
                    // When the page scrolls, size the envelope chart above instead (see SignalChart HeightCssVar)
                    whenScrolling = new
                    {
                        cssVarName = "--dso-envelope-chart-height",
                        measureSelector = ".dso-envelope-panel .dso-canvas-chart",
                        minHeight = 150,
                        maxHeight = 900
                    }
                },
                dotNetRef);
        }
        catch { }
    }

    public async Task EnsureRightSidebarSplitterAsync(ElementReference splitterV2Ref, object dotNetRef)
    {
        if (_splitterV2Js != null) return;
        try
        {
            _splitterV2Js = await _js.InvokeAsync<IJSObjectReference>(
                "signalChartZoom.initRightSidebarSplitter",
                splitterV2Ref,
                new
                {
                    cssVarName = "--dso-decoder-right-width",
                    defaultWidth = 380,
                    minWidth = 280,
                    maxWidth = 650
                },
                dotNetRef);
        }
        catch { }
    }

    public async Task RecheckSnapFitAsync()
    {
        if (_snapDetectorJs != null)
        {
            try
            {
                await _snapDetectorJs.InvokeVoidAsync("recheck");
            }
            catch { }
        }
    }

    public void DisposeSplitters()
    {
        if (_splitterH2Js != null)
        {
            _ = _splitterH2Js.DisposeAsync();
            _splitterH2Js = null;
        }
        if (_splitterV2Js != null)
        {
            _ = _splitterV2Js.DisposeAsync();
            _splitterV2Js = null;
        }
    }

    /// <summary>
    /// Starts reporting (through OnWideLayoutChanged on <paramref name="dotNetRef"/>) whether the viewport is
    /// wide enough to dock the decoder on the right. Matches the 992px breakpoint of the dock-right CSS grid.
    /// </summary>
    public async Task EnsureWideViewportWatcherAsync(object dotNetRef)
    {
        if (_wideWatcherInitialized) return;
        _wideWatcherInitialized = true;
        try
        {
            _wideWatcherJs = await _js.InvokeAsync<IJSObjectReference?>("signalChartZoom.watchMinWidth", DockRightMinWidthPx, dotNetRef);
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        DisposeSplitters();
        if (_wideWatcherJs != null)
        {
            try
            {
                await _wideWatcherJs.InvokeVoidAsync("dispose");
                await _wideWatcherJs.DisposeAsync();
            }
            catch { }
            _wideWatcherJs = null;
        }
        if (_snapDetectorJs != null)
        {
            try
            {
                await _snapDetectorJs.DisposeAsync();
            }
            catch { }
            _snapDetectorJs = null;
        }
    }
}
