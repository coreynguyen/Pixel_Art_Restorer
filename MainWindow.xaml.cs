using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;
using System.Linq;
using System.Text;

namespace App1
{
    public enum SamplingMethod { Median, Mode, Mean, Center }
    public enum ChromaMode { RGB, HSV, YUV }
    public enum ColorSpace { RGB, LAB, HSV, YUV }
    public enum FallbackMode { NearestAnyway, KeepOriginal, MakeTransparent }

    public sealed partial class MainWindow : Window
    {
        private CanvasBitmap? _sourceBitmap, _resultBitmap, _aiSource, _aiResultInput;
        private byte[]? _baseRestoredBytes, _currentViewBytes;
        private int _resW, _resH;
        private List<Color> _importedPalette = new(), _aiOriginalPalette = new(), _aiDistinctPalette = new();
        private ColorSwapConfig? _colorSwapConfig;
        private Dictionary<string, (float H, float S, float V)> _groupSettings = new();

        // SYNC CHANGE: Single shared state for all views
        private (Vector2 pan, float zoom) _sharedViewState = (Vector2.Zero, 1f);

        private CanvasImageBrush? _checkerBrush;
        private bool _isDragging, _pipelineRunning, _needsPipelineUpdate;
        private Vector2 _lastMousePos;
        private CanvasControl? _activeCanvas;
        private readonly ImageProcessor _processor = new();
        private readonly AiRecoveryProcessor _aiProcessor = new();

        public MainWindow()
        {
            this.InitializeComponent();
            if (AppWindow?.TitleBar != null)
            {
                var tb = AppWindow.TitleBar;
                var dark = Color.FromArgb(255, 16, 16, 16);
                var hover = Color.FromArgb(255, 45, 45, 45);
                tb.ForegroundColor = tb.ButtonForegroundColor = tb.ButtonHoverForegroundColor = tb.ButtonPressedForegroundColor = Colors.White;
                tb.BackgroundColor = tb.InactiveBackgroundColor = tb.ButtonBackgroundColor = tb.ButtonInactiveBackgroundColor = dark;
                tb.ButtonHoverBackgroundColor = hover;
                tb.ButtonPressedBackgroundColor = Color.FromArgb(255, 60, 60, 60);
                tb.InactiveForegroundColor = tb.ButtonInactiveForegroundColor = Color.FromArgb(255, 128, 128, 128);
            }

            // Event Bindings
            NbCellW.ValueChanged += (s, e) => InvalidateAll();
            NbCellH.ValueChanged += (s, e) => InvalidateAll();
            NbOffsetX.ValueChanged += (s, e) => InvalidateAll();
            NbOffsetY.ValueChanged += (s, e) => InvalidateAll();

            // Pipeline Triggers
            SlTransTol.ValueChanged += (s, e) => TriggerPipeline();
            SlSoftEdge.ValueChanged += (s, e) => TriggerPipeline();
            SlEdgeExpand.ValueChanged += (s, e) => TriggerPipeline();
            SlEdgeDesaturate.ValueChanged += (s, e) => TriggerPipeline();
            SlEdgeDarken.ValueChanged += (s, e) => TriggerPipeline();
            SlEdgeRadius.ValueChanged += (s, e) => TriggerPipeline();
            SlDespill.ValueChanged += (s, e) => TriggerPipeline();
            ChkTransEnabled.Checked += (s, e) => TriggerPipeline();
            ChkTransEnabled.Unchecked += (s, e) => TriggerPipeline();
            CbChromaMode.SelectionChanged += (s, e) => TriggerPipeline();
            ChkQuantEnabled.Checked += (s, e) => TriggerPipeline();
            ChkQuantEnabled.Unchecked += (s, e) => TriggerPipeline();
            CbColorSpace.SelectionChanged += (s, e) => TriggerPipeline();
            CbFallback.SelectionChanged += (s, e) => TriggerPipeline();
            SlMatchTolerance.ValueChanged += (s, e) => TriggerPipeline();
            SlHueWeight.ValueChanged += (s, e) => TriggerPipeline();
            SlSatWeight.ValueChanged += (s, e) => TriggerPipeline();
            SlLumWeight.ValueChanged += (s, e) => TriggerPipeline();
        }

        // ... [Load/Save Methods Unchanged] ...
        private async void BtnLoad_Click(object sender, RoutedEventArgs e)
        {
            await LoadImage((b) => _sourceBitmap = b);
            TxtStats.Text = _sourceBitmap != null ? $"Loaded: {_sourceBitmap.SizeInPixels.Width}x{_sourceBitmap.SizeInPixels.Height}" : "Load failed";
            _baseRestoredBytes = _currentViewBytes = null; _resultBitmap = null;
            InvalidateAll();
        }
        private async void BtnSave_Click(object sender, RoutedEventArgs e) => await SaveBitmap(_resultBitmap);
        private async Task LoadImage(Action<CanvasBitmap> setter)
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".png"); picker.FileTypeFilter.Add(".jpg"); picker.FileTypeFilter.Add(".bmp");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file != null) { using var s = await file.OpenReadAsync(); setter(await CanvasBitmap.LoadAsync(CanvasDevice.GetSharedDevice(), s)); }
        }
        private async Task SaveBitmap(CanvasBitmap? bmp)
        {
            if (bmp == null) return;
            var picker = new FileSavePicker();
            picker.FileTypeChoices.Add("PNG", new List<string> { ".png" }); picker.SuggestedFileName = "output";
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file != null) { using var s = await file.OpenAsync(FileAccessMode.ReadWrite); await bmp.SaveAsync(s, CanvasBitmapFileFormat.Png); }
        }

        // ... [Auto Detect Methods Unchanged] ...
        private void BtnAutoDetect_Click(object sender, RoutedEventArgs e)
        {
            if (_sourceBitmap == null) return;
            var (cw, ch) = _processor.DetectGridFFT(_sourceBitmap.GetPixelBytes(), (int)_sourceBitmap.SizeInPixels.Width, (int)_sourceBitmap.SizeInPixels.Height);
            NbCellW.Value = cw; NbCellH.Value = ch; TxtStats.Text = $"Detected: {cw}x{ch}"; InvalidateAll();
        }
        private void BtnAutoOffset_Click(object sender, RoutedEventArgs e)
        {
            if (_sourceBitmap == null) return;
            var (ox, oy) = _processor.FindGridOffset(_sourceBitmap.GetPixelBytes(), (int)_sourceBitmap.SizeInPixels.Width, (int)_sourceBitmap.SizeInPixels.Height, (int)NbCellW.Value, (int)NbCellH.Value);
            NbOffsetX.Value = ox; NbOffsetY.Value = oy; TxtStats.Text = $"Offset: ({ox}, {oy})"; InvalidateAll();
        }

        // ... [Process/Pipeline Logic Unchanged] ...
        private async void BtnProcess_Click(object sender, RoutedEventArgs e)
        {
            if (_sourceBitmap == null) return;
            int cw = (int)NbCellW.Value, ch = (int)NbCellH.Value, ox = (int)NbOffsetX.Value, oy = (int)NbOffsetY.Value, merge = (int)SlMergeThreshold.Value;
            SamplingMethod m = (SamplingMethod)CbMethod.SelectedIndex;
            Progress.Visibility = Visibility.Visible; TxtStats.Text = "Processing...";
            await Task.Run(() => {
                var d = CanvasDevice.GetSharedDevice();
                var raw = _sourceBitmap.GetPixelBytes();
                int w = (int)_sourceBitmap.SizeInPixels.Width, h = (int)_sourceBitmap.SizeInPixels.Height;
                var res = _processor.RestoreImageWithMerge(raw, w, h, cw, ch, ox, oy, m, merge, out int pw, out int ph, out _);
                _baseRestoredBytes = res; _currentViewBytes = new byte[res.Length]; Buffer.BlockCopy(res, 0, _currentViewBytes, 0, res.Length);
                _resW = w; _resH = h;
                DispatcherQueue.TryEnqueue(() => {
                    _resultBitmap = CanvasBitmap.CreateFromBytes(d, _currentViewBytes, w, h, DirectXPixelFormat.B8G8R8A8UIntNormalized);
                    TxtStats.Text = $"Restored: {pw}x{ph}"; Progress.Visibility = Visibility.Collapsed; InvalidateAll(); TriggerPipeline();
                });
            });
        }

        // ... [Palette & Swap Logic Unchanged] ...
        private async void BtnLoadPalette_Click(object sender, RoutedEventArgs e)
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".bap");
            picker.FileTypeFilter.Add(".PspPalette");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync(); if (file == null) return;
            try
            {
                var buf = await FileIO.ReadBufferAsync(file); var data = new byte[buf.Length];
                using (var r = Windows.Storage.Streams.DataReader.FromBuffer(buf)) r.ReadBytes(data);
                _importedPalette = file.Name.EndsWith(".bap", StringComparison.OrdinalIgnoreCase) ? PaletteIO.LoadBAP(data) : PaletteIO.LoadPspPalette(Encoding.UTF8.GetString(data));
                TxtPaletteInfo.Text = $"Loaded: {_importedPalette.Count} colors";
            }
            catch (Exception ex) { TxtPaletteInfo.Text = $"Error: {ex.Message}"; }
        }
        private async void BtnSavePaletteBap_Click(object sender, RoutedEventArgs e) { if (_importedPalette.Count == 0) return; var p = new FileSavePicker(); p.FileTypeChoices.Add("BAP", new List<string> { ".bap" }); p.SuggestedFileName = "palette"; InitializeWithWindow.Initialize(p, WindowNative.GetWindowHandle(this)); var f = await p.PickSaveFileAsync(); if (f != null) await FileIO.WriteBytesAsync(f, PaletteIO.SaveBAP(_importedPalette)); }
        private async void BtnSavePalettePsp_Click(object sender, RoutedEventArgs e) { if (_importedPalette.Count == 0) return; var p = new FileSavePicker(); p.FileTypeChoices.Add("PSP", new List<string> { ".PspPalette" }); p.SuggestedFileName = "palette"; InitializeWithWindow.Initialize(p, WindowNative.GetWindowHandle(this)); var f = await p.PickSaveFileAsync(); if (f != null) await FileIO.WriteTextAsync(f, PaletteIO.SavePspPalette(_importedPalette)); }
        private void BtnExtractPalette_Click(object sender, RoutedEventArgs e) { if (_currentViewBytes == null) return; _importedPalette = _processor.ExtractUniquePalette(_currentViewBytes, _resW, _resH); TxtPaletteInfo.Text = $"Extracted: {_importedPalette.Count} colors"; }

        private async void BtnLoadColorGroups_Click(object sender, RoutedEventArgs e) { var p = new FileOpenPicker(); p.FileTypeFilter.Add(".ini"); InitializeWithWindow.Initialize(p, WindowNative.GetWindowHandle(this)); var f = await p.PickSingleFileAsync(); if (f == null) return; try { _colorSwapConfig = ColorSwapConfig.FromIni(await FileIO.ReadTextAsync(f)); CbSwapGroup.Items.Clear(); _groupSettings.Clear(); foreach (var g in _colorSwapConfig.Groups.Keys) { CbSwapGroup.Items.Add(g); _groupSettings[g] = (0, 100, 100); } if (CbSwapGroup.Items.Count > 0) CbSwapGroup.SelectedIndex = 0; TxtSwapInfo.Text = $"Loaded {_colorSwapConfig.Groups.Count} groups"; } catch (Exception ex) { TxtSwapInfo.Text = $"Error: {ex.Message}"; } }
        private async void BtnSaveColorGroups_Click(object sender, RoutedEventArgs e) { if (_colorSwapConfig == null) return; var p = new FileSavePicker(); p.FileTypeChoices.Add("INI", new List<string> { ".ini" }); InitializeWithWindow.Initialize(p, WindowNative.GetWindowHandle(this)); var f = await p.PickSaveFileAsync(); if (f != null) await FileIO.WriteTextAsync(f, _colorSwapConfig.ToIni()); }

        private void OnSwapGroupChanged(object sender, SelectionChangedEventArgs e) { var g = CbSwapGroup.SelectedItem as string; if (g != null && _groupSettings.TryGetValue(g, out var val)) { SlHueShift.Value = val.H; SlSatMult.Value = val.S; SlValMult.Value = val.V; } }
        private void BtnApplySwap_Click(object sender, RoutedEventArgs e) { if (_colorSwapConfig == null || _currentViewBytes == null) return; var g = CbSwapGroup.SelectedItem as string; if (g == null) return; _groupSettings[g] = ((float)SlHueShift.Value, (float)SlSatMult.Value, (float)SlValMult.Value); TriggerPipeline(); }
        private void BtnRandomizeSwap_Click(object sender, RoutedEventArgs e) { var r = new Random(); SlHueShift.Value = r.Next(0, 360); SlSatMult.Value = r.Next(50, 150); SlValMult.Value = r.Next(70, 130); BtnApplySwap_Click(sender, e); }
        private void BtnResetSwap_Click(object sender, RoutedEventArgs e) { SlHueShift.Value = 0; SlSatMult.Value = 100; SlValMult.Value = 100; BtnApplySwap_Click(sender, e); }

        private async void BtnExportSwappedPalette_Click(object sender, RoutedEventArgs e) { if (_colorSwapConfig == null) return; var g = CbSwapGroup.SelectedItem as string; if (string.IsNullOrEmpty(g)) return; var map = _colorSwapConfig.CreateSwapMap(g, (float)(SlHueShift.Value / 360.0), (float)(SlSatMult.Value / 100.0), (float)(SlValMult.Value / 100.0)); var pal = map.Values.Select(c => Color.FromArgb(255, c.R, c.G, c.B)).ToList(); var p = new FileSavePicker(); p.FileTypeChoices.Add("BAP", new List<string> { ".bap" }); p.SuggestedFileName = $"{g}_modified"; InitializeWithWindow.Initialize(p, WindowNative.GetWindowHandle(this)); var f = await p.PickSaveFileAsync(); if (f != null) await FileIO.WriteBytesAsync(f, PaletteIO.SaveBAP(pal)); }

        private void CpTrans_ColorChanged(ColorPicker sender, ColorChangedEventArgs args) => TriggerPipeline();
        private void ChkShowGrid_Click(object sender, RoutedEventArgs e) => InvalidateAll();

        private void TriggerPipeline()
        {
            if (_baseRestoredBytes == null && _sourceBitmap != null) { var b = _sourceBitmap.GetPixelBytes(); _resW = (int)_sourceBitmap.SizeInPixels.Width; _resH = (int)_sourceBitmap.SizeInPixels.Height; _baseRestoredBytes = b; _currentViewBytes = new byte[b.Length]; }
            if (_baseRestoredBytes == null) return;
            _needsPipelineUpdate = true; if (!_pipelineRunning) _ = RunPipeline();
        }

        private async Task RunPipeline()
        {
            _pipelineRunning = true;
            while (_needsPipelineUpdate)
            {
                _needsPipelineUpdate = false;
                Buffer.BlockCopy(_baseRestoredBytes, 0, _currentViewBytes, 0, _baseRestoredBytes.Length);
                bool chroma = ChkTransEnabled.IsChecked == true;
                var chromaColor = CpTrans.Color; var chromaMode = (ChromaMode)CbChromaMode.SelectedIndex;
                int tol = (int)SlTransTol.Value, soft = (int)SlSoftEdge.Value, expand = (int)SlEdgeExpand.Value;
                int desat = (int)SlEdgeDesaturate.Value, dark = (int)SlEdgeDarken.Value, rad = (int)SlEdgeRadius.Value, despill = (int)SlDespill.Value;
                int w = _resW, h = _resH;
                if (chroma) await Task.Run(() => _processor.ApplyChromaKey(_currentViewBytes, w, h, chromaColor, chromaMode, tol, soft, expand, desat, dark, rad, despill));

                bool quant = ChkQuantEnabled.IsChecked == true;
                var space = (ColorSpace)CbColorSpace.SelectedIndex; var fallback = (FallbackMode)CbFallback.SelectedIndex;
                float matchTol = (float)(SlMatchTolerance.Value / 100.0), hueW = (float)(SlHueWeight.Value / 100.0), satW = (float)(SlSatWeight.Value / 100.0), lumW = (float)(SlLumWeight.Value / 100.0);
                var pal = _importedPalette.ToArray();
                if (quant && pal.Length > 0) await Task.Run(() => _processor.QuantizeToPalette(_currentViewBytes, w, h, pal, space, matchTol, hueW, satW, lumW, fallback));

                if (_colorSwapConfig != null && _groupSettings.Count > 0)
                {
                    var compositeMap = new Dictionary<Color, (byte R, byte G, byte B)>();
                    foreach (var kv in _groupSettings) { var groupName = kv.Key; var (H, S, V) = kv.Value; if (H == 0 && S == 100 && V == 100) continue; var partialMap = _colorSwapConfig.CreateSwapMap(groupName, H / 360f, S / 100f, V / 100f); foreach (var pm in partialMap) compositeMap[pm.Key] = pm.Value; }
                    if (compositeMap.Count > 0) await Task.Run(() => _processor.ApplyColorSwap(_currentViewBytes, w, h, compositeMap));
                }
                RefreshResultBitmap();
            }
            _pipelineRunning = false;
        }

        private void RefreshResultBitmap() { _resultBitmap = CanvasBitmap.CreateFromBytes(CanvasDevice.GetSharedDevice(), _currentViewBytes, _resW, _resH, DirectXPixelFormat.B8G8R8A8UIntNormalized); InvalidateAll(); }

        // ... [AI Methods Unchanged] ...
        private async void BtnAiLoadSource_Click(object sender, RoutedEventArgs e) { await LoadImage(b => { _aiSource = b; _aiOriginalPalette = _aiProcessor.ExtractPalette(b.GetPixelBytes()); TxtAiStatus1.Text = $"{_aiOriginalPalette.Count} colors"; }); }
        private void BtnAiGenerate_Click(object sender, RoutedEventArgs e) { if (_aiSource == null) return; _aiDistinctPalette = _aiProcessor.GenerateDistinct(_aiOriginalPalette, CpAiBg.Color); TxtAiStatus1.Text = $"Generated {_aiDistinctPalette.Count}"; }
        private async void BtnAiExport_Click(object sender, RoutedEventArgs e) { if (_aiSource == null || _aiDistinctPalette.Count == 0) return; var p = new FileSavePicker(); p.FileTypeChoices.Add("PNG", new List<string> { ".png" }); p.SuggestedFileName = "flattened"; InitializeWithWindow.Initialize(p, WindowNative.GetWindowHandle(this)); var f = await p.PickSaveFileAsync(); if (f == null) return; var b = _aiSource.GetPixelBytes(); int w = (int)_aiSource.SizeInPixels.Width, h = (int)_aiSource.SizeInPixels.Height; var flat = _aiProcessor.Flatten(b, w, h, _aiOriginalPalette, _aiDistinctPalette, CpAiBg.Color); var bmp = CanvasBitmap.CreateFromBytes(CanvasDevice.GetSharedDevice(), flat, w, h, DirectXPixelFormat.B8G8R8A8UIntNormalized); using var s = await f.OpenAsync(FileAccessMode.ReadWrite); await bmp.SaveAsync(s, CanvasBitmapFileFormat.Png); TxtAiStatus1.Text = "Exported"; }
        private async void BtnAiLoadResult_Click(object sender, RoutedEventArgs e) { await LoadImage(b => { _aiResultInput = b; TxtAiStatus2.Text = "Loaded"; }); }
        private void BtnAiRecover_Click(object sender, RoutedEventArgs e) { if (_aiResultInput == null || _aiDistinctPalette.Count == 0) return; var b = _aiResultInput.GetPixelBytes(); int w = (int)_aiResultInput.SizeInPixels.Width, h = (int)_aiResultInput.SizeInPixels.Height; var rec = _aiProcessor.Recover(b, w, h, _aiOriginalPalette, _aiDistinctPalette); _resultBitmap = CanvasBitmap.CreateFromBytes(CanvasDevice.GetSharedDevice(), rec, w, h, DirectXPixelFormat.B8G8R8A8UIntNormalized); _currentViewBytes = rec; _resW = w; _resH = h; TxtAiStatus2.Text = "Recovered"; InvalidateAll(); }
        private async void BtnAiSave_Click(object sender, RoutedEventArgs e) => await SaveBitmap(_resultBitmap);

        private void Canvas_CreateResources(CanvasControl sender, Microsoft.Graphics.Canvas.UI.CanvasCreateResourcesEventArgs args)
        {
            // BG CHANGE: Update Checkerboard colors (Dark Grey to Grey)
            var t = new CanvasRenderTarget(sender, 16, 16);
            using (var ds = t.CreateDrawingSession())
            {
                ds.Clear(Color.FromArgb(255, 32, 32, 32)); // Darker base
                ds.FillRectangle(0, 0, 8, 8, Color.FromArgb(255, 48, 48, 48)); // Lighter check
                ds.FillRectangle(8, 8, 8, 8, Color.FromArgb(255, 48, 48, 48));
            }
            _checkerBrush = new CanvasImageBrush(sender, t) { ExtendX = CanvasEdgeBehavior.Wrap, ExtendY = CanvasEdgeBehavior.Wrap };
        }

        private void Canvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
        {
            var ds = args.DrawingSession;
            // BG CHANGE: Clear entire canvas to neutral dark grey (not black)
            ds.Clear(Color.FromArgb(255, 32, 32, 32));

            CanvasBitmap? bmp = null;
            if (sender == CanvasSource) bmp = _sourceBitmap;
            else if (sender == CanvasResult) bmp = _resultBitmap ?? _sourceBitmap;
            if (bmp == null) return;

            // SYNC CHANGE: Use shared view state
            var st = _sharedViewState;
            float cw = (float)sender.ActualWidth, ch = (float)sender.ActualHeight;
            float iw = bmp.SizeInPixels.Width, ih = bmp.SizeInPixels.Height;
            float sc = Math.Min(cw / iw, ch / ih) * st.zoom;
            float dw = iw * sc, dh = ih * sc, dx = (cw - dw) / 2 + st.pan.X, dy = (ch - dh) / 2 + st.pan.Y;

            // Draw checkerboard behind the image area (for transparency)
            if (_checkerBrush != null) ds.FillRectangle(dx, dy, dw, dh, _checkerBrush);

            ds.DrawImage(bmp, new Rect(dx, dy, dw, dh), new Rect(0, 0, iw, ih), 1f, CanvasImageInterpolation.NearestNeighbor);

            // GRID CHANGE: Grid only on Source
            if (sender == CanvasSource && ChkShowGrid.IsChecked == true)
            {
                int cellW = (int)NbCellW.Value, cellH = (int)NbCellH.Value, offX = (int)NbOffsetX.Value, offY = (int)NbOffsetY.Value;
                var gc = Color.FromArgb(180, 255, 0, 0);
                for (int x = offX; x <= iw; x += cellW) ds.DrawLine(dx + x * sc, dy, dx + x * sc, dy + dh, gc, 1);
                for (int y = offY; y <= ih; y += cellH) ds.DrawLine(dx, dy + y * sc, dx + dw, dy + y * sc, gc, 1);
            }
            ds.DrawText($"{st.zoom:F1}x", 5, ch - 20, Colors.Gray);
        }

        private void Canvas_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            _isDragging = true;
            _activeCanvas = sender as CanvasControl;
            _lastMousePos = e.GetCurrentPoint((UIElement)sender).Position.ToVector2();
            ((UIElement)sender).CapturePointer(e.Pointer);
        }

        private void Canvas_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!_isDragging || _activeCanvas == null) return;
            var pos = e.GetCurrentPoint((UIElement)sender).Position.ToVector2();
            var d = pos - _lastMousePos;
            _lastMousePos = pos;

            // SYNC CHANGE: Update shared state
            _sharedViewState = (_sharedViewState.pan + d, _sharedViewState.zoom);
            InvalidateAll();
        }

        private void Canvas_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            _isDragging = false;
            _activeCanvas = null!;
            ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        }

        private void Canvas_PointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var c = sender as CanvasControl; if (c == null) return;
            var pt = e.GetCurrentPoint((UIElement)sender);
            var mouse = pt.Position.ToVector2();

            // SYNC CHANGE: Use and update shared state
            var st = _sharedViewState;
            float oldZ = st.zoom, newZ = Math.Clamp(oldZ * (pt.Properties.MouseWheelDelta > 0 ? 1.15f : 0.87f), 0.1f, 50f);
            var center = new Vector2((float)c.ActualWidth / 2, (float)c.ActualHeight / 2);
            var mouseToCenter = mouse - center - st.pan;
            var newPan = st.pan - mouseToCenter * (newZ / oldZ - 1);

            _sharedViewState = (newPan, newZ);
            InvalidateAll();
        }

        private void InvalidateAll() { CanvasSource.Invalidate(); CanvasResult.Invalidate(); }
    }

    public static class PaletteIO
    {
        public static List<Color> LoadBAP(byte[] d) { var c = new List<Color>(); if (d.Length < 16 || d[0] != 'b') throw new Exception("Invalid BAP"); int n = BitConverter.ToInt32(d, 8); for (int i = 0; i < n && 16 + i * 4 + 2 < d.Length; i++) c.Add(Color.FromArgb(255, d[16 + i * 4], d[17 + i * 4], d[18 + i * 4])); return c; }
        public static byte[] SaveBAP(List<Color> c) { var d = new byte[16 + c.Count * 4]; d[0] = (byte)'b'; d[1] = (byte)'a'; d[2] = (byte)'p'; BitConverter.GetBytes(c.Count).CopyTo(d, 8); for (int i = 0; i < c.Count; i++) { d[16 + i * 4] = c[i].R; d[17 + i * 4] = c[i].G; d[18 + i * 4] = c[i].B; } return d; }
        public static List<Color> LoadPspPalette(string t) { var l = t.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries); if (l.Length < 3 || l[0] != "JASC-PAL") throw new Exception("Invalid PSP"); int n = int.Parse(l[2]); var c = new List<Color>(); for (int i = 0; i < n && i + 3 < l.Length; i++) { var p = l[i + 3].Split(' ', '\t'); if (p.Length >= 3) c.Add(Color.FromArgb(255, byte.Parse(p[0]), byte.Parse(p[1]), byte.Parse(p[2]))); } return c; }
        public static string SavePspPalette(List<Color> c) { var sb = new StringBuilder(); sb.AppendLine("JASC-PAL"); sb.AppendLine("0100"); sb.AppendLine(c.Count.ToString()); foreach (var x in c) sb.AppendLine($"{x.R} {x.G} {x.B}"); return sb.ToString(); }
    }

    public class ColorSwapConfig
    {
        public Dictionary<string, Dictionary<string, List<Color>>> Groups { get; } = new();
        public static ColorSwapConfig FromIni(string t) { var cfg = new ColorSwapConfig(); string? sec = null; foreach (var ln in t.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) { var s = ln.Trim(); if (s.StartsWith("[") && s.EndsWith("]")) { sec = s[1..^1]; cfg.Groups[sec] = new(); } else if (sec != null && s.Contains('=')) { var i = s.IndexOf('='); var k = s[..i].Trim().ToLower(); var v = s[(i + 1)..].Trim(); var cols = new List<Color>(); foreach (var p in v.Split('|')) { var h = p.Trim(); if (h.StartsWith("#") && h.Length == 7) try { cols.Add(Color.FromArgb(255, Convert.ToByte(h[1..3], 16), Convert.ToByte(h[3..5], 16), Convert.ToByte(h[5..7], 16))); } catch { } } if (cols.Count > 0) cfg.Groups[sec][k] = cols; } } return cfg; }
        public string ToIni() { var sb = new StringBuilder(); foreach (var g in Groups) { sb.AppendLine($"[{g.Key}]"); foreach (var r in g.Value) sb.AppendLine($"{r.Key}={string.Join(" | ", r.Value.Select(c => $"#{c.R:x2}{c.G:x2}{c.B:x2}"))}"); sb.AppendLine(); } return sb.ToString(); }

        public Dictionary<Color, (byte R, byte G, byte B)> CreateSwapMap(string n, float hShift, float sMult, float vMult)
        {
            var m = new Dictionary<Color, (byte R, byte G, byte B)>();
            if (!Groups.TryGetValue(n, out var g)) return m;

            foreach (var r in g.Values)
                foreach (var c in r)
                {
                    var hsv = RgbToHsv(c.R, c.G, c.B);
                    float h = (hsv.h + hShift) % 1f;
                    if (h < 0) h += 1f;
                    float s = Math.Clamp(hsv.s * sMult, 0, 1), v = Math.Clamp(hsv.v * vMult, 0, 1);
                    var rgb = HsvToRgb(h, s, v);
                    m[c] = rgb;
                }
            return m;
        }

        static (float h, float s, float v) RgbToHsv(byte r, byte g, byte b) { float rf = r / 255f, gf = g / 255f, bf = b / 255f, max = Math.Max(rf, Math.Max(gf, bf)), min = Math.Min(rf, Math.Min(gf, bf)), d = max - min, h = 0, s = max == 0 ? 0 : d / max, v = max; if (d > 0) { if (max == rf) h = (gf - bf) / d + (gf < bf ? 6 : 0); else if (max == gf) h = (bf - rf) / d + 2; else h = (rf - gf) / d + 4; h /= 6; } return (h, s, v); }
        static (byte R, byte G, byte B) HsvToRgb(float h, float s, float v) { float r = v, g = v, b = v; if (s > 0) { h *= 6; int i = (int)h; float f = h - i, p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f)); switch (i % 6) { case 0: r = v; g = t; b = p; break; case 1: r = q; g = v; b = p; break; case 2: r = p; g = v; b = t; break; case 3: r = p; g = q; b = v; break; case 4: r = t; g = p; b = v; break; case 5: r = v; g = p; b = q; break; } } return ((byte)(r * 255), (byte)(g * 255), (byte)(b * 255)); }
    }

    public class ImageProcessor
    {
        // ... DetectGridFFT and FindGridOffset and RestoreImageWithMerge remain unchanged ...
        public (int, int) DetectGridFFT(byte[] bytes, int w, int h)
        {
            var edges = new float[w * h];
            GCHandle hS = GCHandle.Alloc(bytes, GCHandleType.Pinned), hD = GCHandle.Alloc(edges, GCHandleType.Pinned);
            try { unsafe { byte* src = (byte*)hS.AddrOfPinnedObject(); float* dst = (float*)hD.AddrOfPinnedObject(); Parallel.For(1, h - 1, y => { for (int x = 1; x < w - 1; x++) { float gx = -src[((y - 1) * w + x - 1) * 4] + src[((y - 1) * w + x + 1) * 4] - 2 * src[(y * w + x - 1) * 4] + 2 * src[(y * w + x + 1) * 4] - src[((y + 1) * w + x - 1) * 4] + src[((y + 1) * w + x + 1) * 4]; float gy = -src[((y - 1) * w + x - 1) * 4] - 2 * src[((y - 1) * w + x) * 4] - src[((y - 1) * w + x + 1) * 4] + src[((y + 1) * w + x - 1) * 4] + 2 * src[((y + 1) * w + x) * 4] + src[((y + 1) * w + x + 1) * 4]; dst[y * w + x] = MathF.Sqrt(gx * gx + gy * gy); } }); } }
            finally { hS.Free(); hD.Free(); }
            var hP = new float[w]; var vP = new float[h];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { hP[x] += edges[y * w + x]; vP[y] += edges[y * w + x]; }
            return (Math.Max(2, FindPeriod(hP, 4, Math.Min(50, w / 3))), Math.Max(2, FindPeriod(vP, 4, Math.Min(50, h / 3))));
        }
        int FindPeriod(float[] p, int minP, int maxP) { int n = p.Length; float m = p.Average(), std = MathF.Sqrt(p.Select(x => (x - m) * (x - m)).Average()); if (std < 1e-6f) return (minP + maxP) / 2; var norm = p.Select(x => (x - m) / std).ToArray(); var ac = new float[n]; for (int lag = 0; lag < n; lag++) { float sum = 0; for (int i = 0; i < n - lag; i++) sum += norm[i] * norm[i + lag]; ac[lag] = sum / (n - lag); } float maxV = ac[0]; for (int i = Math.Max(2, minP); i < Math.Min(maxP, n / 2); i++) if (ac[i] > ac[i - 1] && ac[i] > ac[i + 1] && ac[i] / maxV > 0.1f) return i; int best = minP; float bestV = ac[minP]; for (int i = minP; i < maxP; i++) if (ac[i] > bestV) { bestV = ac[i]; best = i; } return best; }
        public (int, int) FindGridOffset(byte[] bytes, int w, int h, int cellW, int cellH) { int sX = Math.Min(cellW, 15), sY = Math.Min(cellH, 15); double bestV = double.MaxValue; int bX = 0, bY = 0; unsafe { fixed (byte* src = bytes) { for (int oy = 0; oy < sY; oy++) for (int ox = 0; ox < sX; ox++) { double tv = 0; int cc = 0; int gW = (w - ox) / cellW, gH = (h - oy) / cellH; for (int gy = 0; gy < gH; gy++) for (int gx = 0; gx < gW; gx++) { int sx = ox + gx * cellW, sy = oy + gy * cellH; long sR = 0, sG = 0, sB = 0, sR2 = 0, sG2 = 0, sB2 = 0; int cnt = 0; for (int cy = 0; cy < cellH && sy + cy < h; cy++) for (int cx = 0; cx < cellW && sx + cx < w; cx++) { int i = ((sy + cy) * w + (sx + cx)) * 4; int b = src[i], g = src[i + 1], r = src[i + 2]; sR += r; sG += g; sB += b; sR2 += r * r; sG2 += g * g; sB2 += b * b; cnt++; } if (cnt > 0) { tv += (sR2 - sR * sR / (double)cnt) / cnt + (sG2 - sG * sG / (double)cnt) / cnt + (sB2 - sB * sB / (double)cnt) / cnt; cc++; } } if (cc > 0) { double av = tv / cc; if (av < bestV) { bestV = av; bX = ox; bY = oy; } } } } } return (bX, bY); }

        public unsafe byte[] RestoreImageWithMerge(byte[] src, int w, int h, int cellW, int cellH, int offX, int offY, SamplingMethod method, int merge, out int outW, out int outH, out byte[] pixelArt)
        {
            int gW = Math.Max(1, (w - offX) / cellW), gH = Math.Max(1, (h - offY) / cellH); outW = gW; outH = gH;
            var cc = new (byte B, byte G, byte R, byte A)[gH, gW];
            GCHandle hS = GCHandle.Alloc(src, GCHandleType.Pinned);
            try { byte* sp = (byte*)hS.AddrOfPinnedObject(); Parallel.For(0, gH, gy => { var cols = new List<int>(); var modes = new Dictionary<int, int>(); for (int gx = 0; gx < gW; gx++) { int sx = offX + gx * cellW, sy = offY + gy * cellH; byte fB = 0, fG = 0, fR = 0, fA = 255; if (method == SamplingMethod.Center) { int cx = sx + cellW / 2, cy = sy + cellH / 2; if (cx < w && cy < h) { int i = (cy * w + cx) * 4; fB = sp[i]; fG = sp[i + 1]; fR = sp[i + 2]; fA = sp[i + 3]; } } else if (method == SamplingMethod.Mean) { long sB = 0, sG = 0, sR = 0, sA = 0; int c = 0; for (int y = 0; y < cellH; y++) for (int x = 0; x < cellW; x++) { int px = sx + x, py = sy + y; if (px >= w || py >= h) continue; int i = (py * w + px) * 4; sB += sp[i]; sG += sp[i + 1]; sR += sp[i + 2]; sA += sp[i + 3]; c++; } if (c > 0) { fB = (byte)(sB / c); fG = (byte)(sG / c); fR = (byte)(sR / c); fA = (byte)(sA / c); } } else { cols.Clear(); modes.Clear(); for (int y = 0; y < cellH; y++) for (int x = 0; x < cellW; x++) { int px = sx + x, py = sy + y; if (px >= w || py >= h) continue; int i = (py * w + px) * 4; int col = (sp[i + 3] << 24) | (sp[i + 2] << 16) | (sp[i + 1] << 8) | sp[i]; if (method == SamplingMethod.Mode) { if (!modes.ContainsKey(col)) modes[col] = 0; modes[col]++; } else cols.Add(col); } int final = 0; if (method == SamplingMethod.Mode && modes.Count > 0) final = modes.OrderByDescending(x => x.Value).First().Key; else if (cols.Count > 0) { cols.Sort(); final = cols[cols.Count / 2]; } fB = (byte)(final & 0xFF); fG = (byte)((final >> 8) & 0xFF); fR = (byte)((final >> 16) & 0xFF); fA = (byte)((final >> 24) & 0xFF); } cc[gy, gx] = (fB, fG, fR, fA); } }); } finally { hS.Free(); }
            if (merge > 0) { var labels = new int[gH, gW]; for (int i = 0; i < gH * gW; i++) labels[i / gW, i % gW] = i; int Find(int idx) { int y = idx / gW, x = idx % gW; if (labels[y, x] != idx) labels[y, x] = Find(labels[y, x]); return labels[y, x]; } void Union(int a, int b) { int ra = Find(a), rb = Find(b); if (ra != rb) labels[rb / gW, rb % gW] = ra; } for (int gy = 0; gy < gH; gy++) for (int gx = 0; gx < gW; gx++) { var c1 = cc[gy, gx]; int idx = gy * gW + gx; if (gx < gW - 1) { var c2 = cc[gy, gx + 1]; if (Math.Sqrt((c1.R - c2.R) * (c1.R - c2.R) + (c1.G - c2.G) * (c1.G - c2.G) + (c1.B - c2.B) * (c1.B - c2.B)) < merge) Union(idx, idx + 1); } if (gy < gH - 1) { var c2 = cc[gy + 1, gx]; if (Math.Sqrt((c1.R - c2.R) * (c1.R - c2.R) + (c1.G - c2.G) * (c1.G - c2.G) + (c1.B - c2.B) * (c1.B - c2.B)) < merge) Union(idx, idx + gW); } } for (int i = 0; i < gH * gW; i++) Find(i); var grps = new Dictionary<int, List<(byte B, byte G, byte R, byte A)>>(); for (int gy = 0; gy < gH; gy++) for (int gx = 0; gx < gW; gx++) { int lbl = Find(gy * gW + gx); if (!grps.ContainsKey(lbl)) grps[lbl] = new(); grps[lbl].Add(cc[gy, gx]); } var merged = new Dictionary<int, (byte, byte, byte, byte)>(); foreach (var kv in grps) { var list = kv.Value; list.Sort((a, b) => (a.B + a.G + a.R).CompareTo(b.B + b.G + b.R)); merged[kv.Key] = list[list.Count / 2]; } for (int gy = 0; gy < gH; gy++) for (int gx = 0; gx < gW; gx++) cc[gy, gx] = merged[Find(gy * gW + gx)]; }
            var result = new byte[w * h * 4]; pixelArt = new byte[gW * gH * 4];
            GCHandle hR = GCHandle.Alloc(result, GCHandleType.Pinned), hP = GCHandle.Alloc(pixelArt, GCHandleType.Pinned);
            try { byte* dR = (byte*)hR.AddrOfPinnedObject(), dP = (byte*)hP.AddrOfPinnedObject(); Parallel.For(0, gH, gy => { for (int gx = 0; gx < gW; gx++) { var c = cc[gy, gx]; int pi = (gy * gW + gx) * 4; dP[pi] = c.B; dP[pi + 1] = c.G; dP[pi + 2] = c.R; dP[pi + 3] = c.A; int sx = offX + gx * cellW, sy = offY + gy * cellH; for (int y = 0; y < cellH && sy + y < h; y++) for (int x = 0; x < cellW && sx + x < w; x++) { int di = ((sy + y) * w + (sx + x)) * 4; dR[di] = c.B; dR[di + 1] = c.G; dR[di + 2] = c.R; dR[di + 3] = c.A; } } }); } finally { hR.Free(); hP.Free(); }
            return result;
        }

        // Updated Chroma Key: Strict Transparency
        public unsafe void ApplyChromaKey(byte[] input, int w, int h, Color target, ChromaMode mode, int tol, int soft, int expand, int desat, int dark, int radius, int despill)
        {
            var alpha = new byte[w * h]; var dist = new float[w * h];
            float tH = 0, tS = 0, tV = 0, tU = 0, tVy = 0;
            if (mode == ChromaMode.HSV) { var hsv = RgbToHsv(target.R, target.G, target.B); tH = hsv.h; tS = hsv.s; tV = hsv.v; }
            else if (mode == ChromaMode.YUV) RgbToYuv(target.R, target.G, target.B, out _, out tU, out tVy);

            GCHandle hD = GCHandle.Alloc(input, GCHandleType.Pinned);
            try
            {
                byte* ptr = (byte*)hD.AddrOfPinnedObject();
                Parallel.For(0, w * h, i => {
                    int idx = i * 4; byte b = ptr[idx], g = ptr[idx + 1], r = ptr[idx + 2]; double d = 0;
                    if (mode == ChromaMode.RGB) d = Math.Sqrt((r - target.R) * (r - target.R) + (g - target.G) * (g - target.G) + (b - target.B) * (b - target.B));
                    else if (mode == ChromaMode.HSV) { var hsv = RgbToHsv(r, g, b); float dh = Math.Abs(hsv.h - tH); if (dh > 0.5f) dh = 1f - dh; d = Math.Sqrt(dh * dh * 100 + (hsv.s - tS) * (hsv.s - tS) * 50 + (hsv.v - tV) * (hsv.v - tV) * 50) * 10; }
                    else { RgbToYuv(r, g, b, out _, out float pu, out float pv); d = Math.Sqrt((pu - tU) * (pu - tU) + (pv - tVy) * (pv - tVy)); }
                    dist[i] = (float)d;
                    // FIX: Strict transparency. If dist <= tol, alpha is 0.


                    // Inside ApplyChromaKey loop:
                    if (d <= tol)
                    {
                        alpha[i] = 0;
                        // ZERO OUT the color data for fully transparent pixels 
                        // to prevent sampling/bleeding issues
                        ptr[idx] = 0;     // B
                        ptr[idx + 1] = 0; // G
                        ptr[idx + 2] = 0; // R
                    }


                    else if (soft > 0 && d <= tol + soft) alpha[i] = (byte)(((d - tol) / soft) * 255);
                    else alpha[i] = 255;
                });

                // Expand logic
                for (int iter = 0; iter < expand; iter++) { var tmp = new byte[w * h]; Parallel.For(1, h - 1, y => { for (int x = 1; x < w - 1; x++) { int i = y * w + x; tmp[i] = Math.Min(alpha[i], Math.Min(Math.Min(alpha[i - 1], alpha[i + 1]), Math.Min(alpha[i - w], alpha[i + w]))); } }); Buffer.BlockCopy(tmp, 0, alpha, 0, w * h); }

                // Edge effects logic
                var edgeDist = new float[w * h];
                if (desat > 0 || dark > 0) { for (int i = 0; i < w * h; i++) edgeDist[i] = alpha[i] == 0 ? 0 : float.MaxValue; for (int y = 1; y < h; y++) for (int x = 1; x < w - 1; x++) { int i = y * w + x; if (alpha[i] > 0) edgeDist[i] = Math.Min(edgeDist[i], Math.Min(Math.Min(edgeDist[i - w] + 1, edgeDist[i - w - 1] + 1.414f), Math.Min(edgeDist[i - w + 1] + 1.414f, edgeDist[i - 1] + 1))); } for (int y = h - 2; y >= 0; y--) for (int x = w - 2; x >= 1; x--) { int i = y * w + x; if (alpha[i] > 0) edgeDist[i] = Math.Min(edgeDist[i], Math.Min(Math.Min(edgeDist[i + w] + 1, edgeDist[i + w - 1] + 1.414f), Math.Min(edgeDist[i + w + 1] + 1.414f, edgeDist[i + 1] + 1))); } }

                Parallel.For(0, w * h, i => {
                    int idx = i * 4;
                    ptr[idx + 3] = alpha[i];
                    if (alpha[i] == 0) return; // Fully transparent, do not process colors

                    byte b = ptr[idx], g = ptr[idx + 1], r = ptr[idx + 2]; float factor = edgeDist[i] < radius ? (1f - edgeDist[i] / radius) : 0;
                    if (desat > 0 && factor > 0) { float amt = (desat / 100f) * factor; byte gray = (byte)(r * 0.3f + g * 0.59f + b * 0.11f); r = (byte)(r * (1 - amt) + gray * amt); g = (byte)(g * (1 - amt) + gray * amt); b = (byte)(b * (1 - amt) + gray * amt); }
                    if (dark > 0 && factor > 0) { float amt = (dark / 100f) * factor; r = (byte)(r * (1 - amt)); g = (byte)(g * (1 - amt)); b = (byte)(b * (1 - amt)); }
                    if (despill > 0 && dist[i] < tol + soft + 50) { float f = (despill / 100f) * (1f - Math.Min(1f, dist[i] / (tol + soft + 50))); if (target.R > 200 && target.B > 200 && target.G < 100) { byte mn = Math.Min(r, b); byte ex = (byte)Math.Max(0, mn - g); r = (byte)(r - ex * f); b = (byte)(b - ex * f); } else if (target.G > 200 && target.R < 100 && target.B < 100) { byte ex = (byte)Math.Max(0, g - Math.Max(r, b)); g = (byte)(g - ex * f); } }
                    ptr[idx] = b; ptr[idx + 1] = g; ptr[idx + 2] = r;
                });
            }
            finally { hD.Free(); }
        }

        // Updated Quantize: Respect Transparency
        public unsafe void QuantizeToPalette(byte[] input, int w, int h, Color[] palette, ColorSpace space, float tol, float hW, float sW, float lW, FallbackMode fallback)
        {
            if (palette.Length == 0) return;
            var pal = palette.Select(c => (c.R, c.G, c.B, Lab: RgbToLab(c.R, c.G, c.B), Hsv: RgbToHsv(c.R, c.G, c.B))).ToArray();
            float maxDist = tol * 255 * 3;
            GCHandle hD = GCHandle.Alloc(input, GCHandleType.Pinned);
            try
            {
                byte* ptr = (byte*)hD.AddrOfPinnedObject();
                Parallel.For(0, w * h, i => {
                    int idx = i * 4;
                    // FIX: If transparent (Alpha near 0), skip quantization to keep it transparent.
                    // Or set to "Magic Pink" if that was preferred, but standard is alpha preservation.
                    if (ptr[idx + 3] < 128)
                    {
                        // Ensure it stays transparent so it doesn't get picked up by a black color in palette
                        ptr[idx + 3] = 0;
                        return;
                    }

                    byte b = ptr[idx], g = ptr[idx + 1], r = ptr[idx + 2];
                    float bestD = float.MaxValue; int bestI = -1; var srcLab = RgbToLab(r, g, b); var srcHsv = RgbToHsv(r, g, b);
                    for (int p = 0; p < pal.Length; p++)
                    {
                        float d = 0;
                        if (space == ColorSpace.RGB) d = (r - pal[p].R) * (r - pal[p].R) + (g - pal[p].G) * (g - pal[p].G) + (b - pal[p].B) * (b - pal[p].B);
                        else if (space == ColorSpace.LAB) { var pL = pal[p].Lab; d = (srcLab.L - pL.L) * (srcLab.L - pL.L) * lW + (srcLab.a - pL.a) * (srcLab.a - pL.a) + (srcLab.b - pL.b) * (srcLab.b - pL.b); }
                        else if (space == ColorSpace.HSV) { var pH = pal[p].Hsv; float dh = Math.Abs(srcHsv.h - pH.h); if (dh > 0.5f) dh = 1f - dh; d = dh * dh * 360 * 360 * hW + (srcHsv.s - pH.s) * (srcHsv.s - pH.s) * 100 * 100 * sW + (srcHsv.v - pH.v) * (srcHsv.v - pH.v) * 100 * 100 * lW; }
                        else { RgbToYuv(r, g, b, out float sy, out float su, out float sv); RgbToYuv(pal[p].R, pal[p].G, pal[p].B, out float py, out float pu, out float pv); d = (sy - py) * (sy - py) * lW + (su - pu) * (su - pu) + (sv - pv) * (sv - pv); }
                        if (d < bestD) { bestD = d; bestI = p; }
                    }
                    if (bestI >= 0 && (tol >= 1f || bestD <= maxDist)) { ptr[idx] = pal[bestI].B; ptr[idx + 1] = pal[bestI].G; ptr[idx + 2] = pal[bestI].R; }
                    else if (fallback == FallbackMode.MakeTransparent) ptr[idx + 3] = 0;
                });
            }
            finally { hD.Free(); }
        }

        // Updated Swap: Strict Matching for Linking INI to Image
        public void ApplyColorSwap(byte[] input, int w, int h, Dictionary<Color, (byte R, byte G, byte B)> map)
        {
            if (map.Count == 0) return;

            // Pre-calculate hash lookups for speed
            var exactMap = new Dictionary<int, (byte R, byte G, byte B)>();
            foreach (var kv in map)
            {
                int val = kv.Key.B | (kv.Key.G << 8) | (kv.Key.R << 16);
                exactMap[val] = kv.Value;
            }

            Parallel.For(0, w * h, i => {
                int idx = i * 4;
                if (input[idx + 3] < 128) return;

                // Read current pixel
                byte b = input[idx], g = input[idx + 1], r = input[idx + 2];
                int key = b | (g << 8) | (r << 16);

                // STRICT LINKING: Only swap if the pixel matches the INI color exactly
                if (exactMap.TryGetValue(key, out var newVal))
                {
                    input[idx] = newVal.B;
                    input[idx + 1] = newVal.G;
                    input[idx + 2] = newVal.R;
                }
            });
        }

        public List<Color> ExtractUniquePalette(byte[] input, int w, int h) { var cols = new HashSet<int>(); for (int i = 0; i < w * h; i++) if (input[i * 4 + 3] >= 128) cols.Add(input[i * 4] | (input[i * 4 + 1] << 8) | (input[i * 4 + 2] << 16)); return cols.Select(c => Color.FromArgb(255, (byte)((c >> 16) & 0xFF), (byte)((c >> 8) & 0xFF), (byte)(c & 0xFF))).ToList(); }
        static (float h, float s, float v) RgbToHsv(byte r, byte g, byte b) { float rf = r / 255f, gf = g / 255f, bf = b / 255f, max = Math.Max(rf, Math.Max(gf, bf)), min = Math.Min(rf, Math.Min(gf, bf)), d = max - min, h = 0, s = max == 0 ? 0 : d / max, v = max; if (d > 0) { if (max == rf) h = (gf - bf) / d + (gf < bf ? 6 : 0); else if (max == gf) h = (bf - rf) / d + 2; else h = (rf - gf) / d + 4; h /= 6; } return (h, s, v); }
        static void RgbToYuv(byte r, byte g, byte b, out float y, out float u, out float v) { y = 0.299f * r + 0.587f * g + 0.114f * b; u = -0.14713f * r - 0.28886f * g + 0.436f * b; v = 0.615f * r - 0.51499f * g - 0.10001f * b; }
        static (float L, float a, float b) RgbToLab(byte r, byte g, byte b) { double rr = r / 255.0, gg = g / 255.0, bb = b / 255.0; rr = rr > 0.04045 ? Math.Pow((rr + 0.055) / 1.055, 2.4) : rr / 12.92; gg = gg > 0.04045 ? Math.Pow((gg + 0.055) / 1.055, 2.4) : gg / 12.92; bb = bb > 0.04045 ? Math.Pow((bb + 0.055) / 1.055, 2.4) : bb / 12.92; double x = (rr * 0.4124 + gg * 0.3576 + bb * 0.1805) / 0.95047, y = (rr * 0.2126 + gg * 0.7152 + bb * 0.0722) / 1.0, z = (rr * 0.0193 + gg * 0.1192 + bb * 0.9505) / 1.08883; x = x > 0.008856 ? Math.Pow(x, 1.0 / 3.0) : (7.787 * x) + 16.0 / 116.0; y = y > 0.008856 ? Math.Pow(y, 1.0 / 3.0) : (7.787 * y) + 16.0 / 116.0; z = z > 0.008856 ? Math.Pow(z, 1.0 / 3.0) : (7.787 * z) + 16.0 / 116.0; return ((float)(116.0 * y - 16.0), (float)(500.0 * (x - y)), (float)(200.0 * (y - z))); }
    }

    public class AiRecoveryProcessor
    {
        // Unchanged
        public List<Color> ExtractPalette(byte[] bytes) { var cols = new HashSet<int>(); for (int i = 0; i < bytes.Length / 4; i++) if (bytes[i * 4 + 3] >= 128) cols.Add(bytes[i * 4] | (bytes[i * 4 + 1] << 8) | (bytes[i * 4 + 2] << 16)); return cols.Select(c => Color.FromArgb(255, (byte)((c >> 16) & 0xFF), (byte)((c >> 8) & 0xFF), (byte)(c & 0xFF))).ToList(); }
        public List<Color> GenerateDistinct(List<Color> orig, Color bg) { var dist = new List<Color>(); var rand = new Random(42); foreach (var _ in orig) { byte r, g, b; int att = 0; do { r = (byte)rand.Next(256); g = (byte)rand.Next(256); b = (byte)rand.Next(256); att++; } while (att < 100 && dist.Any(c => Math.Abs(c.R - r) + Math.Abs(c.G - g) + Math.Abs(c.B - b) < 50)); dist.Add(Color.FromArgb(255, r, g, b)); } return dist; }
        public byte[] Flatten(byte[] bytes, int w, int h, List<Color> orig, List<Color> dist, Color bg) { var output = new byte[w * h * 4]; var lookup = orig.Zip(dist, (o, d) => (o, d)).ToDictionary(x => x.o.B | (x.o.G << 8) | (x.o.R << 16), x => x.d); for (int i = 0; i < w * h; i++) { int idx = i * 4; if (bytes[idx + 3] < 128) { output[idx] = bg.B; output[idx + 1] = bg.G; output[idx + 2] = bg.R; output[idx + 3] = 255; } else { int c = bytes[idx] | (bytes[idx + 1] << 8) | (bytes[idx + 2] << 16); if (lookup.TryGetValue(c, out var dc)) { output[idx] = dc.B; output[idx + 1] = dc.G; output[idx + 2] = dc.R; output[idx + 3] = 255; } else Buffer.BlockCopy(bytes, idx, output, idx, 4); } } return output; }
        public byte[] Recover(byte[] bytes, int w, int h, List<Color> orig, List<Color> dist) { var output = new byte[w * h * 4]; var lookup = dist.Zip(orig, (d, o) => (d, o)).ToDictionary(x => x.d, x => x.o); for (int i = 0; i < w * h; i++) { int idx = i * 4; byte b = bytes[idx], g = bytes[idx + 1], r = bytes[idx + 2]; int bestD = int.MaxValue; Color best = Color.FromArgb(255, r, g, b); foreach (var kv in lookup) { int dr = r - kv.Key.R, dg = g - kv.Key.G, db = b - kv.Key.B, d = dr * dr + dg * dg + db * db; if (d < bestD) { bestD = d; best = kv.Value; } } output[idx] = best.B; output[idx + 1] = best.G; output[idx + 2] = best.R; output[idx + 3] = bytes[idx + 3]; } return output; }
    }

}