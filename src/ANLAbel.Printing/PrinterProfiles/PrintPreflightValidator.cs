using System.IO;
using System.Security.Cryptography;
using System.Text;
using ANLAbel.Barcode.Options;
using ANLAbel.Barcode.Renderers;
using ANLAbel.Core.Text;
using ANLAbel.Core.Data;
using ANLAbel.Core.Barcode;
using ANLAbel.Core.Enums;
using ANLAbel.Core.Expressions;
using ANLAbel.Core.Expressions.Formulas;
using ANLAbel.Core.Geometry;
using ANLAbel.Core.Models;
using ANLAbel.Core.Printing;
using ANLAbel.Printing.RenderPipeline;

namespace ANLAbel.Printing.PrinterProfiles;

public sealed class PrintPreflightValidator
{
    private static readonly IQrCapacityProvider QrCapacityProvider = new QrCapacityTable();
    private readonly IBarcodeRenderer _barcodeRenderer;

    public PrintPreflightValidator()
        : this(new ZxingBarcodeRenderer())
    {
    }

    public PrintPreflightValidator(IBarcodeRenderer barcodeRenderer)
    {
        _barcodeRenderer = barcodeRenderer;
    }

    public PrintPreflightResult Validate(
        LabelTemplate template,
        IReadOnlyList<IReadOnlyDictionary<string, string>?> rows,
        int? printDpi = null,
        int? printDpiY = null,
        CancellationToken cancellationToken = default,
        IProgress<PrintPreflightProgress>? progress = null)
    {
        var issues = new List<PrintPreflightIssue>();
        // Not-printable objects (NiceLabel 10 Design > Not Printable) are not checked for print.
        var visibleItems = template.Objects.Where(item => item.IsVisible && item.IsPrintable).ToArray();
        var totalUnits = Math.Max(1, visibleItems.Length * Math.Max(1, rows.Count));
        var completedUnits = 0;
        var reportStride = Math.Max(1, totalUnits / 100);
        progress?.Report(new PrintPreflightProgress(0, totalUnits));
        ValidateLabelStock(template, issues);
        ValidatePrintDpi(template, issues);
        ValidatePrintScale(template, issues);
        ValidatePrintMethod(template, issues);

        foreach (var item in visibleItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateObjectWithinLabel(template, item, issues);
            ValidateTextFont(item, issues);
            ValidateImage(item, printDpi, printDpiY ?? printDpi, issues);
            ValidateBarcodeModuleSizeAtPrintDpi(item, printDpi, printDpiY ?? printDpi, issues);
            ValidateLinearBarcodeModuleAtPrintDpi(item, printDpi, printDpiY ?? printDpi, issues);
            ValidateBarcodeApplicationGeometry(item, issues);
            ValidateCode39RatioAndQuietZone(item, printDpi, printDpiY ?? printDpi, issues);
            ValidateBearerBars(item, printDpi, printDpiY ?? printDpi, issues);
            ValidateStrokeAtPrintDpi(item, printDpi, printDpiY ?? printDpi, issues);
            for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = rows[rowIndex];
                if (!VisibilityConditionContract.IsShown(item.VisibilityCondition, row))
                {
                    // Hidden for this row by its visibility condition: nothing prints to check.
                    continue;
                }

                if (TryResolveExpression(item, row, rowIndex, issues, out var data))
                {
                    // Content mask (NiceLabel 10 Source > Mask) applies before every content check.
                    data = ContentMaskContract.ApplyTo(item, data);
                    ValidateTextGlyphCoverage(item, data, rowIndex, issues);

                    switch (item.Type)
                    {
                        case ObjectType.Text:
                            ValidateTextWithinLabel(template, item, data, rowIndex, issues);
                            break;
                        case ObjectType.BarcodeCode128:
                        case ObjectType.QRCode:
                        case ObjectType.DataMatrix:
                            ValidateBarcode(item, data, rowIndex, issues, printDpi, printDpiY ?? printDpi);
                            ValidateLinearSymbolWithinLabel(template, item, data, printDpi, rowIndex, issues);
                            break;
                        case ObjectType.TextBox:
                            ValidateTextBox(item, data, rowIndex, issues);
                            break;
                    }
                }

                completedUnits++;
                if (completedUnits % reportStride == 0)
                {
                    progress?.Report(new PrintPreflightProgress(completedUnits, totalUnits));
                }
            }
        }

        progress?.Report(new PrintPreflightProgress(totalUnits, totalUnits));
        return new PrintPreflightResult(issues);
    }

    /// <summary>
    /// Resolves row data once, reporting binding failures as the root issue.
    /// Dependent content checks must not run against a failed binding's fallback
    /// value. Object-level geometry and configuration checks remain independent.
    /// </summary>
    private static bool TryResolveExpression(
        LabelObject item,
        IReadOnlyDictionary<string, string>? row,
        int rowIndex,
        List<PrintPreflightIssue> issues,
        out string data)
    {
        data = item.Text;
        if (string.IsNullOrWhiteSpace(item.BindingExpression))
        {
            return true;
        }

        if (row is null)
        {
            data = item.BindingExpression;
            return true;
        }

        if (FormulaBindingEvaluator.LooksLikeFormula(item.BindingExpression))
        {
            var result = FormulaBindingEvaluator.Evaluate(item.BindingExpression, row);
            if (result.Errors.Count > 0)
            {
                issues.Add(new PrintPreflightIssue(
                    rowIndex + 1,
                    item.Name,
                    item.Type.ToString(),
                    $"Formula binding error: {string.Join("; ", result.Errors)}"));
                return false;
            }
            data = result.Value;
            return true;
        }

        var fields = BindingExpressionEvaluator.GetFields(item.BindingExpression);
        // Braces with nothing between them name no column; say so instead of
        // reporting a column with a blank name.
        if (fields.Any(string.IsNullOrWhiteSpace))
        {
            issues.Add(new PrintPreflightIssue(
                rowIndex + 1,
                item.Name,
                item.Type.ToString(),
                "Placeholder {} has no field name, so this object would print blank. Type a column name between the braces or remove them."));
            return false;
        }

        var missing = fields
            .Where(field => !FieldNameResolver.TryGetValue(row, field, out _, out _))
            .Select(field => field.Trim())
            .ToArray();
        if (missing.Length > 0)
        {
            issues.Add(new PrintPreflightIssue(
                rowIndex + 1,
                item.Name,
                item.Type.ToString(),
                $"Missing field(s) in Excel data: {string.Join(", ", missing)}. This object will print blank for this row."));
            return false;
        }

        data = BindingExpressionEvaluator.Evaluate(item.BindingExpression, row);
        return true;
    }

    /// <summary>
    /// Warns when a fixed-size matrix barcode's module would print at under ~2 physical
    /// dots on the printer's actual DPI (print-preview-reliability-plan R5/item 8) —
    /// modules that small are unreliable to scan on industrial thermal printers. Only
    /// meaningful for <see cref="QrSizingMode.FixedVersionAndModuleSize"/>, where the
    /// module size in pixels is an explicit design choice rather than computed to fit
    /// the label. Row-independent (depends only on object config), so it is checked once
    /// per object rather than once per row.
    /// </summary>
    private static void ValidateBarcodeModuleSizeAtPrintDpi(LabelObject item, int? printDpiX, int? printDpiY, List<PrintPreflightIssue> issues)
    {
        if (printDpiX is null || printDpiX <= 0 || printDpiY is null || printDpiY <= 0 || item.QrDpi <= 0 || !item.IsSquare2DCodeLike() || item.QrSizingMode != QrSizingMode.FixedVersionAndModuleSize)
        {
            return;
        }

        var effectiveDotsX = item.QrModuleSizePx * (double)printDpiX.Value / item.QrDpi;
        var effectiveDotsY = item.QrModuleSizePx * (double)printDpiY.Value / item.QrDpi;
        if (effectiveDotsX < 2 || effectiveDotsY < 2)
        {
            issues.Add(new PrintPreflightIssue(
                0,
                item.Name,
                item.Type.ToString(),
                $"Module is only ~{effectiveDotsX:0.#}×{effectiveDotsY:0.#} dot(s) when printed at {printDpiX}×{printDpiY} DPI — likely to fail scanning. Increase Module px, set QrDpi to match the printer, or use Auto size."));
        }
    }

    /// <summary>
    /// Industrial 1D module (X-dimension) check at print-plan DPI. Uses the authored
    /// <see cref="LabelObject.BarcodeModuleWidthMm"/> when set; otherwise estimates
    /// module width from the object frame and the encoded module count. Sub-2-dot
    /// modules and values below the industrial X floor are reported (not silently
    /// stretched). Row-independent when X is authored; when derived, uses empty
    /// data-free geometry only for fixed text samples via the vector encode.
    /// </summary>
    private void ValidateLinearBarcodeModuleAtPrintDpi(
        LabelObject item,
        int? printDpiX,
        int? printDpiY,
        List<PrintPreflightIssue> issues)
    {
        if (printDpiX is null || printDpiX <= 0 || printDpiY is null || printDpiY <= 0)
        {
            return;
        }

        if (item.Type is not ObjectType.BarcodeCode128 || item.IsSquare2DCodeLike())
        {
            return;
        }

        var dpi = Math.Min(printDpiX.Value, printDpiY.Value);
        if (!TryResolveLinearModule(item, dpi, out var resolution))
        {
            return;
        }

        var retailAdvice = RetailMagnificationContract.Check(GetEffectiveBarcodeSymbology(item), resolution.EffectiveModuleWidthMm, resolution.Dpi);
        var retailHeightAdvice = RetailMagnificationContract.CheckHeight(GetEffectiveBarcodeSymbology(item), item.HeightMm);
        if (!string.IsNullOrEmpty(retailAdvice))
        {
            issues.Add(new PrintPreflightIssue(0, item.Name, item.Type.ToString(), retailAdvice, IsBlocking: false));
        }

        if (!string.IsNullOrEmpty(retailHeightAdvice))
        {
            issues.Add(new PrintPreflightIssue(0, item.Name, item.Type.ToString(), retailHeightAdvice, IsBlocking: false));
        }

        // A virtual print at 203 DPI showed a 3-dot narrow bar reduced by 2 dots no
        // longer scans; keep the same 2-dot floor as the module check below.
        var remainingNarrowDots = resolution.ModuleDots - item.BarcodeBarWidthReductionDots;
        if (item.BarcodeBarWidthReductionDots > 0
            && remainingNarrowDots < LinearBarcodeModuleContract.MinimumModuleDots)
        {
            var allowed = Math.Max(0, resolution.ModuleDots - LinearBarcodeModuleContract.MinimumModuleDots);
            issues.Add(new PrintPreflightIssue(
                0,
                item.Name,
                item.Type.ToString(),
                $"Bar width reduction of {item.BarcodeBarWidthReductionDots} dot(s) leaves the narrow bar {Math.Max(0, remainingNarrowDots)} dot(s) wide ({resolution.ModuleDots} dot(s) at {resolution.Dpi} DPI), below the {LinearBarcodeModuleContract.MinimumModuleDots}-dot minimum, so the barcode may not scan. Use at most {allowed} dot(s) of reduction or increase X-dimension."));
        }

        if (!resolution.HasIndustrialRisk)
        {
            return;
        }

        // Owner decision 2026-11-01: an authored X blocks only below 2 printer dots; from 2 dots up
        // to the 0.19 mm industrial floor it warns. A frame-derived X only warns, as before.
        issues.Add(new PrintPreflightIssue(
            0,
            item.Name,
            item.Type.ToString(),
            LinearBarcodeModuleContract.FormatIndustrialRiskMessage(resolution),
            IsBlocking: item.BarcodeModuleWidthMm > 0 && resolution.IsBelowMinimumDots));
    }

    /// <summary>
    /// Effective linear X at <paramref name="dpi"/>: the authored module width when
    /// set, otherwise frame width / logical module count for the static sample.
    /// </summary>
    private bool TryResolveLinearModule(LabelObject item, int dpi, out LinearBarcodeModuleResolution resolution)
    {
        resolution = default;
        try
        {
            if (item.BarcodeModuleWidthMm > 0)
            {
                resolution = LinearBarcodeModuleContract.Resolve(item.BarcodeModuleWidthMm, dpi);
            }
            else
            {
                // Legacy: derive module from frame / pure logical module count.
                // Do NOT use frame-scaled RenderBarcodeVector.WidthModules — that is
                // pixel columns after stretch (~1 printer dot per column), which
                // falsely fails every comfortable frame-owned 1D barcode.
                var barcodeType = BarcodeTypeMapper.ToRendererType(item.BarcodeSymbology);
                if (!_barcodeRenderer.ValidateData(item.Text ?? string.Empty, barcodeType)
                    && string.IsNullOrEmpty(item.BindingExpression))
                {
                    // Bound rows are validated per-row; static empty data cannot estimate modules.
                    return false;
                }

                var sample = BarcodeCheckDigitContract.ToEncodedPayload(
                    item,
                    string.IsNullOrEmpty(item.Text) ? "0" : item.Text);
                if (!_barcodeRenderer.ValidateData(sample, barcodeType))
                {
                    return false;
                }

                var options = CreateBarcodeRenderOptions(item);
                var logicalModules = _barcodeRenderer.CountLinearModules(sample, barcodeType, options);
                if (logicalModules is null or <= 0)
                {
                    return false;
                }

                resolution = LinearBarcodeModuleContract.ResolveForObject(
                    authoredModuleWidthMm: 0,
                    frameWidthMm: item.WidthMm,
                    totalModules: logicalModules.Value,
                    dpi: dpi);
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    private static void ValidateObjectWithinLabel(LabelTemplate template, LabelObject item, List<PrintPreflightIssue> issues)
    {
        var bounds = GetObjectBoundsMm(item);
        if (bounds.Left >= 0
            && bounds.Top >= 0
            && bounds.Right <= template.WidthMm
            && bounds.Bottom <= template.HeightMm)
        {
            return;
        }

        issues.Add(new PrintPreflightIssue(
            0,
            item.Name,
            item.Type.ToString(),
            $"Object extends outside the design label bounds ({template.WidthMm:0.##} x {template.HeightMm:0.##} mm). Move it inside the label so preview and print do not clip it."));
    }

    private static void ValidateTextFont(LabelObject item, List<PrintPreflightIssue> issues)
    {
        if (item.Type is not (ObjectType.Text or ObjectType.TextBox)
            || string.IsNullOrWhiteSpace(item.Style.FontFamily)
            || TextBoxOverflowDetector.IsFontAvailable(item.Style.FontFamily))
        {
            return;
        }

        var requested = item.Style.FontFamily.Trim();
        var fallback = TextBoxOverflowDetector.ResolveFontFamilyName(requested);
        issues.Add(new PrintPreflightIssue(
            0,
            item.Name,
            item.Type.ToString(),
            $"Font '{requested}' is not installed on this machine. Preview and print will use '{fallback}', so install the font or choose an approved installed family before production printing."));
    }

    private static void ValidateImage(LabelObject item, int? printDpiX, int? printDpiY, List<PrintPreflightIssue> issues)
    {
        if (item.Type != ObjectType.Image)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(item.ImageDataBase64))
        {
            issues.Add(new PrintPreflightIssue(
                0,
                item.Name,
                item.Type.ToString(),
                "Image has no embedded data. Replace the image before production printing."));
            return;
        }

        if (!ImageRasterContract.IsSupported(item.ImageRasterMode))
        {
            issues.Add(new PrintPreflightIssue(
                0,
                item.Name,
                item.Type.ToString(),
                $"Image raster mode '{item.ImageRasterMode}' is not supported by this build. Choose DriverManaged or an approved monochrome mode before production printing."));
            return;
        }

        byte[] bytes;
        try
        {
            // Refuse obviously oversized payloads before WPF allocates a decoder
            // buffer. Templates remain portable, but a corrupt/hostile image
            // cannot freeze the preflight worker with an unbounded allocation.
            const int maxEncodedBytes = 64 * 1024 * 1024;
            const int maxBase64Characters = ((maxEncodedBytes + 2) / 3) * 4;
            if (item.ImageDataBase64.Length > maxBase64Characters)
            {
                throw new InvalidDataException("embedded image payload is larger than 64 MB");
            }
            bytes = Convert.FromBase64String(item.ImageDataBase64);
            if (bytes.Length == 0 || bytes.Length > maxEncodedBytes)
            {
                throw new InvalidDataException("embedded image payload is empty or larger than 64 MB");
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or ArgumentException)
        {
            issues.Add(new PrintPreflightIssue(
                0,
                item.Name,
                item.Type.ToString(),
                $"Image data is not a valid embedded bitmap ({ex.Message}). Reinsert the image before printing."));
            return;
        }

        try
        {
            // Decode through the same versioned transform used by the designer
            // and print presenter. This makes a monochrome/alpha policy an
            // evidence-bearing contract instead of a driver-side surprise.
            var bitmap = ImageRasterizer.Decode(item.ImageDataBase64, item.ImageRasterMode)
                ?? throw new InvalidDataException("the configured raster policy could not decode the image");

            // Decode dimensions are attacker-controlled even when the encoded
            // payload is small (a highly-compressed PNG can otherwise allocate
            // gigabytes on the preflight worker). Keep the production path
            // bounded before measuring the image against the printer grid.
            const long maxDecodedPixels = 64_000_000;
            var decodedPixels = (long)bitmap.PixelWidth * bitmap.PixelHeight;
            if (decodedPixels <= 0 || decodedPixels > maxDecodedPixels)
            {
                throw new InvalidDataException("decoded image is empty or larger than 64 megapixels");
            }

            if ((item.ImagePixelWidth > 0 && item.ImagePixelWidth != bitmap.PixelWidth)
                || (item.ImagePixelHeight > 0 && item.ImagePixelHeight != bitmap.PixelHeight))
            {
                throw new InvalidDataException(
                    $"stored source dimensions {item.ImagePixelWidth}x{item.ImagePixelHeight} do not match decoded {bitmap.PixelWidth}x{bitmap.PixelHeight}");
            }

            var payloadFingerprint = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(item.ImageDataBase64)));
            var identity = ImageRasterContract.Describe(
                payloadFingerprint,
                item.ImageDataBase64.Length,
                item.ImageRasterMode,
                bitmap.PixelWidth,
                bitmap.PixelHeight);
            if (!identity.IsValid)
            {
                throw new InvalidDataException("image raster identity is incomplete");
            }

            // A picture kept at its original size is drawn at its own resolution.
            var drawn = PictureLayoutContract.Place(
                item.PictureSizing,
                0,
                0,
                item.WidthMm,
                item.HeightMm,
                bitmap.PixelWidth,
                bitmap.PixelHeight,
                bitmap.DpiX,
                bitmap.DpiY,
                25.4);
            var observation = ImageResolutionContract.Observe(
                bitmap.PixelWidth,
                bitmap.PixelHeight,
                item.PictureSizing == PictureSizing.Original ? drawn.Width : item.WidthMm,
                item.PictureSizing == PictureSizing.Original ? drawn.Height : item.HeightMm);
            var dpiX = printDpiX.GetValueOrDefault();
            var dpiY = printDpiY.GetValueOrDefault();
            if (dpiX > 0
                && dpiY > 0
                && !observation.MeetsDeviceGrid(dpiX, dpiY))
            {
                issues.Add(new PrintPreflightIssue(
                    0,
                    item.Name,
                    item.Type.ToString(),
                    $"Image source density is only {observation.EffectivePpiX:0.#}×{observation.EffectivePpiY:0.#} PPI in its {item.WidthMm:0.##}×{item.HeightMm:0.##} mm frame, below the effective {dpiX}×{dpiY} DPI printer grid. Use a higher-resolution image or reduce the frame before production printing.",
                    // Owner decision 2026-11-01: a soft picture warns; it does not stop the print.
                    IsBlocking: false));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            issues.Add(new PrintPreflightIssue(
                0,
                item.Name,
                item.Type.ToString(),
                $"Image could not be decoded for printing ({ex.Message}). Reinsert the image before production printing."));
        }
    }

    private static void ValidateTextGlyphCoverage(LabelObject item, string data, int rowIndex, List<PrintPreflightIssue> issues)
    {
        if (item.Type is not (ObjectType.Text or ObjectType.TextBox))
        {
            return;
        }

        var observation = TextBoxOverflowDetector.ObserveFont(item, data);
        // A missing family already has a template-level diagnostic. Do not
        // duplicate it with glyphs measured against the deterministic fallback.
        if (!observation.RequestedFamilyAvailable
            || !observation.GlyphMapAvailable
            || !observation.HasMissingGlyphs)
        {
            return;
        }

        issues.Add(new PrintPreflightIssue(
            rowIndex + 1,
            item.Name,
            item.Type.ToString(),
            $"Font '{observation.RequestedFamily}' has no glyph(s) for {observation.MissingGlyphSummary}. Install a family covering this data or choose an approved font before production printing."));
    }

    private static void ValidateTextWithinLabel(LabelTemplate template, LabelObject item, string data, int rowIndex, List<PrintPreflightIssue> issues)
    {
        if (TextBoxOverflowDetector.ShouldConstrainToBox(item))
        {
            ValidateTextBox(item, data, rowIndex, issues);
            return;
        }

        var value = string.IsNullOrEmpty(data) ? " " : data;
        var widthDip = MmConverter.MmToDip(item.WidthMm);
        var heightDip = MmConverter.MmToDip(item.HeightMm);
        double textWidth;
        double textHeight;
        TextLayoutMetrics metrics;
        if (TextBoxOverflowDetector.HasExplicitLineHeight(item))
        {
            var layout = TextBoxOverflowDetector.CreateTextLayout(item, value, widthDip, heightDip, constrainToBox: false, System.Windows.Media.Brushes.Black);
            metrics = layout.Metrics;
            textWidth = metrics.WidthDip;
            textHeight = metrics.HeightDip;
        }
        else
        {
            var text = TextBoxOverflowDetector.CreateFormattedText(item, value, System.Windows.Media.Brushes.Black);
            TextBoxOverflowDetector.ApplyLayoutBounds(text, item, widthDip, heightDip, constrainToBox: false);
            metrics = TextBoxOverflowDetector.Measure(text, item, widthDip, heightDip, constrainToBox: false, sourceValue: value);
            textWidth = text.WidthIncludingTrailingWhitespace;
            textHeight = text.Height;
        }

        // Keep this check on the exact shared text policy used by the designer
        // and print renderer: explicit center/right text is bounded to the
        // alignment frame, while left-aligned static text remains auto-sized.
        var contentWidth = TextBoxOverflowDetector.GetContentWidthDip(item, widthDip, constrainToBox: false);
        var xDip = MmConverter.MmToDip(item.XMm) + Math.Max(0, (widthDip - contentWidth) / 2);
        var yDip = MmConverter.MmToDip(item.YMm) + metrics.VerticalOffsetDip;
        var rightDip = item.Style.Alignment == ANLAbel.Core.Enums.TextAlignmentMode.Left
            ? xDip + textWidth
            : xDip + contentWidth;
        var bottomDip = yDip + textHeight;

        // The print turns the text with its frame, about the frame centre (as the
        // barcode check above does), so a quarter-turned text is measured where it lands.
        var quarterTurn = TransformedBoundsContract.NormalizeRotation(item.Rotation);
        if (quarterTurn != 0)
        {
            var centerX = MmConverter.MmToDip(item.XMm) + widthDip / 2;
            var centerY = MmConverter.MmToDip(item.YMm) + heightDip / 2;
            (xDip, yDip, rightDip, bottomDip) = quarterTurn switch
            {
                90 => (centerX - (bottomDip - centerY), centerY + (xDip - centerX), centerX - (yDip - centerY), centerY + (rightDip - centerX)),
                180 => (2 * centerX - rightDip, 2 * centerY - bottomDip, 2 * centerX - xDip, 2 * centerY - yDip),
                _ => (centerX + (yDip - centerY), centerY - (rightDip - centerX), centerX + (bottomDip - centerY), centerY - (xDip - centerX))
            };
        }

        var labelWidthDip = MmConverter.MmToDip(template.WidthMm);
        var labelHeightDip = MmConverter.MmToDip(template.HeightMm);
        if (xDip >= 0 && yDip >= 0 && rightDip <= labelWidthDip && bottomDip <= labelHeightDip)
        {
            return;
        }

        issues.Add(new PrintPreflightIssue(
            rowIndex + 1,
            item.Name,
            item.Type.ToString(),
            "Text extends outside the design label for this row. Shorten the data, reduce font size, move the object, or use Text Box so preview and print do not clip it."));
    }

    private void ValidateBarcode(LabelObject item, string data, int rowIndex, List<PrintPreflightIssue> issues, int? printDpi = null, int? printDpiY = null)
    {
        var applicationSymbology = GetEffectiveBarcodeSymbology(item);
        var checkDigitErrors = BarcodeCheckDigitContract.Validate(item, applicationSymbology, data);
        foreach (var checkDigitError in checkDigitErrors)
        {
            issues.Add(new PrintPreflightIssue(rowIndex + 1, item.Name, item.Type.ToString(), checkDigitError));
        }

        if (checkDigitErrors.Count > 0 && item.BarcodeCheckDigitPolicy == BarcodeCheckDigitPolicy.Generate)
        {
            // No check digit can be generated; the data errors above already say why.
            return;
        }

        // Validate, render and size the payload the symbol will actually encode.
        data = BarcodeCheckDigitContract.ToEncodedPayload(item, data);
        var applicationErrors = BarcodeApplicationContract.ValidateData(
            item.BarcodeApplicationProfile,
            applicationSymbology,
            data);
        if (applicationErrors.Count > 0)
        {
            issues.Add(new PrintPreflightIssue(
                rowIndex + 1,
                item.Name,
                item.Type.ToString(),
                string.Join(" ", applicationErrors)));
            return;
        }

        // A space at either end usually comes from an export (ERP, Excel) and is
        // encoded like any other character, so a scanner reads "SP-0001 ".
        // Printed as the data says; the operator is told (not blocked).
        if (data.Trim().Length > 0 && data.Trim().Length != data.Length)
        {
            issues.Add(new PrintPreflightIssue(
                rowIndex + 1,
                item.Name,
                item.Type.ToString(),
                "Barcode data starts or ends with a space, which scanners read as part of the code. Remove the space in the data source if it is not intended.",
                IsBlocking: false));
        }

        // "1,200": a quantity from an Excel cell in comma style (#,##0). The
        // comma is encoded too, so the receiving system reads "1,200" where
        // NiceLabel printed 1200. Printed as the data says; the operator is told.
        if (item.Type == ObjectType.BarcodeCode128
            && !item.IsSquare2DCodeLike()
            && System.Text.RegularExpressions.Regex.IsMatch(data, "^[+-]?[0-9]{1,3}(?:,[0-9]{3})+(?:\\.[0-9]+)?$"))
        {
            issues.Add(new PrintPreflightIssue(
                rowIndex + 1,
                item.Name,
                item.Type.ToString(),
                "Barcode data looks like a number with thousands separators, usually the number format of an Excel cell; scanners read the separators too. Use a format without separators in the data source if they are not intended.",
                IsBlocking: false));
        }

        if (item.BarcodeHriPlacement != BarcodeHriPlacement.None
            && BarcodeHriMaskContract.IsUsed(item.BarcodeHriMask))
        {
            var unmaskedHri = BarcodeCheckDigitContract.FormatHriText(
                applicationSymbology,
                data,
                item.BarcodeCheckDigitPolicy,
                item.BarcodeHriShowCheckDigit,
                CustomCheckDigitAlgorithm.FromObject(item));
            var maskError = BarcodeHriMaskContract.Validate(item.BarcodeHriMask, item.BarcodeHriMaskCharacter, unmaskedHri);
            if (!string.IsNullOrEmpty(maskError))
            {
                issues.Add(new PrintPreflightIssue(rowIndex + 1, item.Name, item.Type.ToString(), maskError));
            }
        }

        var barcodeType = item.Type switch
        {
            ObjectType.QRCode => BarcodeType.QRCode,
            ObjectType.DataMatrix => BarcodeType.DataMatrix,
            _ => BarcodeTypeMapper.ToRendererType(item.BarcodeSymbology)
        };

        // A chosen Data Matrix size that cannot hold the data does not encode; say why.
        if (FixedDataMatrixSizeProblem(item, data) is { } sizeProblem)
        {
            issues.Add(new PrintPreflightIssue(rowIndex + 1, item.Name, item.Type.ToString(), sizeProblem));
            return;
        }

        // Render as the print does: plan DPI, falling back to the object's own DPI.
        var dpiX = printDpi is > 0 ? printDpi.Value : item.QrDpi > 0 ? item.QrDpi : 203;
        var dpiY = printDpiY is > 0 ? printDpiY.Value : dpiX;
        var renderError = ValidateBarcodeCanRender(item, data, barcodeType, dpiX, dpiY, out var rendered, out var symbolHeightMm);
        if (renderError is not null)
        {
            issues.Add(new PrintPreflightIssue(rowIndex + 1, item.Name, item.Type.ToString(), $"Invalid {barcodeType} data. {renderError}"));
            return;
        }

        // One 2D size issue per row, the most basic first: a fixed QR version that
        // cannot hold the data, then a frame below the symbol's minimum size, then
        // a symbol that needs more printer dots than the frame has.
        if (ValidateFixedQrCapacity(item, data, rowIndex, issues)
            || ValidateMatrixFrameForRow(item, data, rowIndex, issues))
        {
            return;
        }

        ValidateMatrixSymbolFitsFrame(item, rendered, dpiX, dpiY, symbolHeightMm, rowIndex, issues);
    }

    /// <summary>Reports a fixed QR version that cannot hold this row's data; true when it did.</summary>
    private static bool ValidateFixedQrCapacity(LabelObject item, string data, int rowIndex, List<PrintPreflightIssue> issues)
    {
        if (FixedQrCapacityProblem(item, data) is not { } problem)
        {
            return false;
        }

        issues.Add(new PrintPreflightIssue(rowIndex + 1, item.Name, item.Type.ToString(), problem));
        return true;
    }

    /// <summary>
    /// The issue text when the QR's fixed version cannot hold <paramref name="data"/>,
    /// otherwise null. The designer marks the object with the same text, so a
    /// fixed-version code is not told to enlarge a frame its version decides.
    /// </summary>
    public static string? FixedQrCapacityProblem(LabelObject item, string data)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Type != ObjectType.QRCode || item.QrSizingMode != QrSizingMode.FixedVersionAndModuleSize)
        {
            return null;
        }

        var version = item.QrFixedVersion;
        if (QrVersionHelper.IsValidVersion(version)
            && QrCapacityProvider.CanEncodeByteMode(data, version, item.QrErrorCorrection))
        {
            return null;
        }

        var byteCount = Encoding.UTF8.GetByteCount(data);
        var capacity = QrVersionHelper.IsValidVersion(version)
            ? QrCapacityProvider.GetByteModeCapacity(version, item.QrErrorCorrection)
            : 0;
        return $"Fixed QR capacity exceeded: {byteCount} UTF-8 byte(s) for version {version} / {item.QrErrorCorrection}, capacity {capacity}. Choose a larger version, reduce data, or use Auto size.";
    }

    /// <summary>
    /// The issue text when the chosen Data Matrix size cannot hold
    /// <paramref name="data"/> (the encoded payload), otherwise null. NiceLabel 10
    /// refuses such a code rather than enlarging it, and so does print here.
    /// Data that does not encode at any size is left to the render check.
    /// </summary>
    public static string? FixedDataMatrixSizeProblem(LabelObject item, string data)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!DataMatrixSymbolSizes.HasChosenSize(item)
            || DataMatrixSymbolSizes.Cells(item.DataMatrixSymbolSize) is not { } cells
            || string.IsNullOrEmpty(data)
            || MatrixCounter.CountMatrixModules(data, BarcodeType.DataMatrix, BarcodeRenderOptions.FromObject(item)) is not null)
        {
            return null;
        }

        var automatic = LabelObjectCloner.Clone(item);
        automatic.DataMatrixSymbolSize = DataMatrixSymbolSize.Auto;
        if (MatrixCounter.CountMatrixModules(data, BarcodeType.DataMatrix, BarcodeRenderOptions.FromObject(automatic)) is null)
        {
            return null;
        }

        return $"Fixed Data Matrix size exceeded: {data.Length} character(s) do not fit {cells.Rows}x{cells.Columns}. Choose a larger size or Auto.";
    }

    private static readonly ZxingBarcodeRenderer MatrixCounter = new();

    /// <summary>
    /// A SizedFromX linear symbol prints at its production width for this row
    /// (X-dimension × modules), from the left edge of its frame, so a long value
    /// runs past the frame. The frame-only bounds check cannot see that, and a
    /// symbol cut off at the label edge does not scan (B05).
    /// </summary>
    private void ValidateLinearSymbolWithinLabel(
        LabelTemplate template,
        LabelObject item,
        string data,
        int? printDpi,
        int rowIndex,
        List<PrintPreflightIssue> issues)
    {
        // An empty cell is reported by the data check; measuring it would fall back
        // to the template's sample text.
        if (!LinearBarcodeProductionWidth.IsLinearBarcodeObject(item) || string.IsNullOrWhiteSpace(data))
        {
            return;
        }

        var dpi = printDpi is > 0 ? printDpi.Value : item.QrDpi > 0 ? item.QrDpi : 203;
        var symbolWidthMm = LinearBarcodeProductionWidth.ResolveSymbolWidthMm(item, _barcodeRenderer, dpi, data);
        if (!double.IsFinite(symbolWidthMm) || symbolWidthMm <= item.WidthMm + 0.01)
        {
            return;
        }

        // The print rotates the symbol with its frame, about the frame centre;
        // along the frame's width it starts where its anchoring point puts it.
        var halfWidth = item.WidthMm / 2;
        var halfHeight = item.HeightMm / 2;
        var centerX = item.XMm + halfWidth;
        var centerY = item.YMm + halfHeight;
        var start = LinearBarcodeProductionWidth.AnchorOffsetMm(item, symbolWidthMm);
        var (left, top, right, bottom) = TransformedBoundsContract.NormalizeRotation(item.Rotation) switch
        {
            90 => (centerX - halfHeight, centerY - halfWidth + start, centerX + halfHeight, centerY - halfWidth + start + symbolWidthMm),
            180 => (centerX + halfWidth - start - symbolWidthMm, centerY - halfHeight, centerX + halfWidth - start, centerY + halfHeight),
            270 => (centerX - halfHeight, centerY + halfWidth - start - symbolWidthMm, centerX + halfHeight, centerY + halfWidth - start),
            _ => (item.XMm + start, item.YMm, item.XMm + start + symbolWidthMm, item.YMm + item.HeightMm)
        };
        const double toleranceMm = 0.01;
        if (left >= -toleranceMm
            && top >= -toleranceMm
            && right <= template.WidthMm + toleranceMm
            && bottom <= template.HeightMm + toleranceMm)
        {
            return;
        }

        // No per-row width in the text, so the same overflow on many rows groups
        // into one line with its row numbers. The symbol may be narrower than the
        // label and still run past its edge from where the frame starts.
        issues.Add(new PrintPreflightIssue(
            rowIndex + 1,
            item.Name,
            item.Type.ToString(),
            $"Barcode for this row extends past the label edge at its X-dimension; the design label is {template.WidthMm:0.##} x {template.HeightMm:0.##} mm. Shorten the data, reduce the X-dimension or move the barcode inside the label."));
    }

    /// <summary>
    /// A 2D symbol prints with at least one printer dot per module. When the row's
    /// data needs more modules than the frame holds, the print squeezes a square
    /// code below one dot per module or draws a PDF417 past its frame (B04: a
    /// frame that is too small must block). Uses the bitmap the render check just
    /// drew at the plan DPI, so each row is encoded once.
    /// </summary>
    private static void ValidateMatrixSymbolFitsFrame(
        LabelObject item,
        BarcodePixelImage? pixels,
        int dpiX,
        int dpiY,
        double symbolHeightMm,
        int rowIndex,
        List<PrintPreflightIssue> issues)
    {
        if (pixels is null || MatrixSymbolFitsFrame(item, pixels, dpiX, dpiY, symbolHeightMm))
        {
            return;
        }

        issues.Add(new PrintPreflightIssue(
            rowIndex + 1,
            item.Name,
            item.Type.ToString(),
            $"2D barcode for this row does not fit its frame at {dpiX} DPI with one printer dot per module; it would be squeezed or cut off. Enlarge the frame or shorten the data."));
    }

    /// <summary>
    /// True unless a 2D symbol drawn with one printer dot per module needs more
    /// dots than its frame has (<paramref name="symbolHeightMm"/> is the frame
    /// height left for the symbol). The designer marks the object with the same rule.
    /// </summary>
    public static bool MatrixSymbolFitsFrame(LabelObject item, BarcodePixelImage pixels, int dpiX, int dpiY, double symbolHeightMm)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(pixels);
        if (!item.IsSquare2DCodeLike())
        {
            return true;
        }

        var frameDotsX = Math.Max(1, (int)Math.Round(item.WidthMm / 25.4 * dpiX, MidpointRounding.AwayFromZero));
        var frameDotsY = Math.Max(1, (int)Math.Round(symbolHeightMm / 25.4 * dpiY, MidpointRounding.AwayFromZero));
        return pixels.WidthPixels <= frameDotsX && pixels.HeightPixels <= frameDotsY;
    }

    /// <summary>Reports a frame below the symbol's minimum size for this row; true when it did.</summary>
    private static bool ValidateMatrixFrameForRow(
        LabelObject item,
        string data,
        int rowIndex,
        List<PrintPreflightIssue> issues)
    {
        if (!item.IsSquare2DCodeLike())
        {
            return false;
        }

        // A bound row must fit the physical encoding/readability minimum, not
        // the available-space-dependent size recommended during authoring.
        // Fixed mode still requires its selected version/module geometry.
        var requiredSizeMm = QrObjectGeometryContract.ResolveMinimumSizeMm(item, data, QrCapacityProvider);
        if (requiredSizeMm is null)
        {
            return false;
        }

        var authoredSizeMm = Math.Min(item.WidthMm, item.HeightMm);
        if (requiredSizeMm.Value <= authoredSizeMm + QrObjectGeometryContract.SizeToleranceMm)
        {
            return false;
        }

        issues.Add(new PrintPreflightIssue(
            rowIndex + 1,
            item.Name,
            item.Type.ToString(),
            $"2D barcode frame is too small for this row: requires at least {requiredSizeMm.Value:0.##} mm but the authored frame is {authoredSizeMm:0.##} mm. Increase the frame or choose a fixed module/version that fits."));
        return true;
    }

    private static void ValidateTextBox(LabelObject item, string data, int rowIndex, List<PrintPreflightIssue> issues)
    {
        if (TextBoxOverflowDetector.ShouldBlockOverflow(item)
            && TextBoxOverflowDetector.IsOverflowing(
                item,
                data,
                MmConverter.MmToDip(item.WidthMm),
                MmConverter.MmToDip(item.HeightMm)))
        {
            issues.Add(new PrintPreflightIssue(
                rowIndex + 1,
                item.Name,
                item.Type.ToString(),
                item.Type == ObjectType.Text
                    ? "Fixed text frame overflow. Increase the frame or reduce text/font size."
                    : "Text box overflow. Increase object size or reduce text/font size."));
        }
    }

    private string? ValidateBarcodeCanRender(
        LabelObject item,
        string data,
        BarcodeType type,
        int dpiX,
        int dpiY,
        out BarcodePixelImage? rendered,
        out double symbolHeightMm)
    {
        rendered = null;
        symbolHeightMm = item.HeightMm;
        if (!_barcodeRenderer.ValidateData(data, type))
        {
            return "Check empty text, unsupported characters, or required length.";
        }

        // Lay out and render as the print does: at the plan DPI and, for an
        // X-sized linear barcode, at this row's production width.
        var symbolWidthMm = LinearBarcodeProductionWidth.ResolveSymbolWidthMm(item, _barcodeRenderer, dpiX, data);
        var hriLayout = BarcodeHriTextLayout.Measure(
            type,
            BarcodeCheckDigitContract.HriMeasureText(item, data),
            symbolWidthMm,
            item.HeightMm,
            item.BarcodeHriPlacement,
            item.BarcodeTextFontSizePt,
            item.BarcodeHriFontFamily,
            item.BarcodeHriBold);
        if (!hriLayout.IsValid)
        {
            return hriLayout.ErrorMessage;
        }

        try
        {
            symbolHeightMm = hriLayout.IsEnabled ? hriLayout.SymbolHeightMm : item.HeightMm;
            var options = CreateBarcodeRenderOptions(item);
            rendered = dpiY != dpiX && _barcodeRenderer is INonSquareBarcodeRenderer nonSquare
                ? nonSquare.RenderBarcode(data, type, symbolWidthMm, symbolHeightMm, dpiX, dpiY, options)
                : _barcodeRenderer.RenderBarcode(data, type, symbolWidthMm, symbolHeightMm, dpiX, options);
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ex.Message;
        }
    }

    private static RectMm GetObjectBoundsMm(LabelObject item)
    {
        if (item.Type == ObjectType.Line)
        {
            var endXMm = item.LineEndXMm == 0 && item.LineEndYMm == 0 ? item.XMm + item.WidthMm : item.LineEndXMm;
            var endYMm = item.LineEndXMm == 0 && item.LineEndYMm == 0 ? item.YMm + item.HeightMm : item.LineEndYMm;
            var lineBounds = LineBoundsContract.GetBounds(
                item.XMm,
                item.YMm,
                endXMm,
                endYMm,
                item.Style.OutlineStyle,
                item.Style.BorderThicknessMm);
            return new RectMm(
                lineBounds.Left,
                lineBounds.Top,
                lineBounds.Right,
                lineBounds.Bottom);
        }

        var borderPaddingMm = item.Type is ObjectType.Rectangle or ObjectType.Ellipse
            && item.Style.OutlineStyle != OutlineStyle.None
            ? Math.Max(0, item.Style.BorderThicknessMm) / 2
            : 0;
        var transformed = TransformedBoundsContract.GetBounds(item);
        return new RectMm(
            transformed.Left - borderPaddingMm,
            transformed.Top - borderPaddingMm,
            transformed.Right + borderPaddingMm,
            transformed.Bottom + borderPaddingMm);
    }

    private static BarcodeRenderOptions CreateBarcodeRenderOptions(LabelObject item)
        => BarcodeRenderOptions.FromObject(item);

    /// <summary>
    /// A line or outline thinner than one printer dot prints faint or not at
    /// all, while the designer still draws it at least one screen pixel wide.
    /// Reported as advice: the operator may want a hairline on a fine printer.
    /// </summary>
    private static void ValidateStrokeAtPrintDpi(LabelObject item, int? printDpiX, int? printDpiY, List<PrintPreflightIssue> issues)
    {
        if (item.Type is not (ObjectType.Line or ObjectType.Rectangle or ObjectType.Ellipse)
            || item.Style.OutlineStyle == OutlineStyle.None
            || item.Style.BorderThicknessMm <= 0
            || printDpiX is not > 0)
        {
            return;
        }

        var dpi = Math.Max(printDpiX.Value, printDpiY is > 0 ? printDpiY.Value : printDpiX.Value);
        var dotMm = LinearBarcodeModuleContract.OnePrinterDotMm(dpi);
        if (item.Style.BorderThicknessMm + 1e-9 >= dotMm)
        {
            return;
        }

        issues.Add(new PrintPreflightIssue(
            0,
            item.Name,
            item.Type.ToString(),
            $"Line thickness {item.Style.BorderThicknessMm:0.###} mm is thinner than one printer dot ({dotMm:0.###} mm at {dpi} DPI), so it may print faint or not at all although the designer shows it. Use at least {Math.Ceiling(dotMm * 1000) / 1000:0.###} mm.",
            IsBlocking: false));
    }

    private void ValidateBearerBars(LabelObject item, int? printDpiX, int? printDpiY, List<PrintPreflightIssue> issues)
    {
        if (item.BearerBarStyle == BearerBarStyle.None)
        {
            return;
        }

        if (item.IsSquare2DCodeLike())
        {
            issues.Add(new PrintPreflightIssue(
                0,
                item.Name,
                item.Type.ToString(),
                "Bearer bars are only supported on 1D linear barcodes (such as ITF-14, Code 128, Code 39), not 2D matrix symbols. Set BearerBarStyle to None."));
            return;
        }

        LinearBarcodeModuleResolution? x = null;
        if (printDpiX is > 0 && printDpiY is > 0
            && TryResolveLinearModule(item, Math.Min(printDpiX.Value, printDpiY.Value), out var resolved))
        {
            x = resolved;
        }

        var thicknessMm = BearerBarContract.ResolveThicknessMm(item, x?.EffectiveModuleWidthMm);
        if (thicknessMm < 0.2 || thicknessMm > 5.0)
        {
            issues.Add(new PrintPreflightIssue(
                0,
                item.Name,
                item.Type.ToString(),
                $"Bearer bar thickness is {thicknessMm:0.##} mm, outside the standard range of 0.2 to 5.0 mm."));
        }

        // Frame bearers are drawn at the symbol edges; when the quiet zone is
        // narrower than the bar, the vertical bearers cover the outer bars.
        if (item.BearerBarStyle != BearerBarStyle.Frame || x is not { } module)
        {
            return;
        }

        var quietZoneMm = Math.Max(0, item.QrQuietZoneModules) * module.EffectiveModuleWidthMm;
        if (quietZoneMm + 1e-6 < thicknessMm)
        {
            var requiredModules = (int)Math.Ceiling((thicknessMm / module.EffectiveModuleWidthMm) - 1e-9);
            issues.Add(new PrintPreflightIssue(
                0,
                item.Name,
                item.Type.ToString(),
                $"Frame bearer bars are {thicknessMm:0.##} mm thick but the quiet zone is only {quietZoneMm:0.##} mm ({item.QrQuietZoneModules} modules), so the side bars cover the first and last bars of the barcode. Increase quiet zone to at least {requiredModules} modules, make the bearer thinner, or use top/bottom bearer bars."));
        }
    }

    private static void ValidateCode39RatioAndQuietZone(
        LabelObject item,
        int? printDpiX,
        int? printDpiY,
        List<PrintPreflightIssue> issues)
    {
        if (item.Type is not ObjectType.BarcodeCode128 || item.BarcodeSymbology != BarcodeSymbology.Code39)
        {
            return;
        }

        var dpi = printDpiX.HasValue && printDpiX.Value > 0 ? printDpiX.Value : 300;
        var effectiveX = item.BarcodeModuleWidthMm > 0
            ? LinearBarcodeModuleContract.Resolve(item.BarcodeModuleWidthMm, dpi).EffectiveModuleWidthMm
            : 0;

        if (item.Code39WideNarrowRatio != Code39WideNarrowRatio.LegacyEngineDefault)
        {
            if (effectiveX > 0 && !Code39RatioContract.IsLegal(item.Code39WideNarrowRatio, effectiveX))
            {
                issues.Add(new PrintPreflightIssue(
                    0,
                    item.Name,
                    item.Type.ToString(),
                    $"Code 39 wide:narrow ratio 2.0:1 requires an effective X-dimension of at least {Code39RatioContract.Ratio2MinimumXmm:0.###} mm (current effective X is {effectiveX:0.###} mm at {dpi} DPI). Choose a ratio of 2.2:1 or higher, or increase the module width."));
            }
        }

        if (effectiveX > 0)
        {
            var requiredQzMm = Code39RatioContract.RequiredQuietZoneMmPerSide(effectiveX);
            var observedQzMm = Code39RatioContract.ObservedQuietZoneMmPerSide(
                item.QrQuietZoneModules,
                LinearBarcodeModuleContract.Resolve(item.BarcodeModuleWidthMm, dpi));
            if (observedQzMm + 1e-6 < requiredQzMm)
            {
                issues.Add(new PrintPreflightIssue(
                    0,
                    item.Name,
                    item.Type.ToString(),
                    $"Code 39 quiet zone is {observedQzMm:0.##} mm per side ({item.QrQuietZoneModules} modules), which is below the required standard minimum of {requiredQzMm:0.##} mm (at least max(10X, 2.54 mm)). Increase quiet zone modules to at least {Math.Ceiling(requiredQzMm / effectiveX)}."));
            }
        }
    }

    private static void ValidateLabelStock(LabelTemplate template, List<PrintPreflightIssue> issues)
    {
        var decision = LabelStockContract.Evaluate(
            template.WidthMm,
            template.HeightMm,
            template.PrinterProfile.PhysicalWidthMm,
            template.PrinterProfile.PhysicalHeightMm,
            template.PrinterProfile.PaperName);
        if (!decision.IsAllowed)
        {
            issues.Add(new PrintPreflightIssue(
                0,
                "Template",
                "LabelStock",
                decision.Diagnostic));
            return;
        }

        var profile = template.PrinterProfile;
        var sheet = SheetLayoutContract.Evaluate(
            template.WidthMm,
            template.HeightMm,
            profile.PhysicalWidthMm,
            profile.PhysicalHeightMm,
            profile.OffsetXMm,
            profile.OffsetYMm,
            profile.LabelsAcross,
            profile.LabelsDown,
            profile.HorizontalGapMm,
            profile.VerticalGapMm);
        if (!sheet.IsAllowed)
        {
            issues.Add(new PrintPreflightIssue(
                0,
                "Template",
                "LabelStock",
                sheet.Diagnostic));
        }
    }

    private static void ValidatePrintDpi(LabelTemplate template, List<PrintPreflightIssue> issues)
    {
        var decision = IndustrialPrintDpiContract.Evaluate(
            template.PrinterProfile.Dpi,
            template.Dpi);
        if (decision.IsAllowed)
        {
            return;
        }

        issues.Add(new PrintPreflightIssue(
            0,
            "Template",
            "PrintDpi",
            decision.Diagnostic));
    }

    private static void ValidatePrintScale(LabelTemplate template, List<PrintPreflightIssue> issues)
    {
        var decision = PrintScaleContract.Evaluate(
            template.PrinterProfile.ScaleX,
            template.PrinterProfile.ScaleY);
        if (decision.IsAllowed)
        {
            return;
        }

        issues.Add(new PrintPreflightIssue(
            0,
            "Template",
            "PrintScale",
            decision.Diagnostic));
    }

    private static void ValidatePrintMethod(LabelTemplate template, List<PrintPreflightIssue> issues)
    {
        if (template.PrinterProfile.PrintMethod == PrintMethod.PrinterNative)
        {
            var printerName = string.IsNullOrWhiteSpace(template.PrinterProfile.PrinterName)
                ? "(none)"
                : template.PrinterProfile.PrinterName;
            issues.Add(new PrintPreflightIssue(
                0,
                "Template",
                "PrinterProfile",
                $"Print method is set to PrinterNative, but a verified thermal direct-command driver is not configured for printer '{printerName}'. Switch PrintMethod to ApplicationGraphic for exact designer rendering."));
        }
    }

    private static void ValidateBarcodeApplicationGeometry(LabelObject item, List<PrintPreflightIssue> issues)
    {
        if (item.Type is not (ObjectType.BarcodeCode128 or ObjectType.QRCode or ObjectType.DataMatrix)
            || item.BarcodeApplicationProfile == BarcodeApplicationProfile.General)
        {
            return;
        }

        var errors = BarcodeApplicationContract.ValidateGeometry(
            item.BarcodeApplicationProfile,
            GetEffectiveBarcodeSymbology(item),
            item.QrQuietZoneModules,
            item.ShowBarcodeText,
            item.BarcodeTextFontSizePt);
        foreach (var error in errors)
        {
            issues.Add(new PrintPreflightIssue(0, item.Name, item.Type.ToString(), error));
        }
    }

    private static BarcodeSymbology GetEffectiveBarcodeSymbology(LabelObject item)
        => item.Type switch
        {
            ObjectType.QRCode => BarcodeSymbology.QRCode,
            ObjectType.DataMatrix => BarcodeSymbology.DataMatrix,
            _ => item.BarcodeSymbology
        };

}

public sealed record PrintPreflightIssue(
    int RowNumber,
    string ObjectName,
    string ObjectType,
    string Message,
    bool IsBlocking = true)
{
    public string Summary => RowNumber <= 0
        ? $"Template, {ObjectName} ({ObjectType}): {Message}"
        : $"Row {RowNumber}, {ObjectName} ({ObjectType}): {Message}";
}

/// <summary>
/// Progress for a potentially large preflight.  Units are object/row checks,
/// not labels printed; this keeps the value deterministic even when a template
/// contains both row-independent and row-dependent diagnostics.
/// </summary>
public sealed record PrintPreflightProgress(int CompletedUnits, int TotalUnits)
{
    public int Percent => TotalUnits <= 0
        ? 100
        : Math.Clamp((int)Math.Round(CompletedUnits * 100d / TotalUnits), 0, 100);
}

internal readonly record struct RectMm(double Left, double Top, double Right, double Bottom);

public sealed record PrintPreflightResult(IReadOnlyList<PrintPreflightIssue> Issues)
{
    public bool IsSuccess => Issues.All(issue => !issue.IsBlocking);

    public string ToUserMessage(int maxIssues = 5)
    {
        var blocking = Issues.Where(issue => issue.IsBlocking).ToArray();
        if (blocking.Length == 0)
        {
            return "Print preflight passed.";
        }

        var groups = blocking.GroupBy(issue => (
            issue.ObjectName,
            issue.ObjectType,
            issue.Message,
            IsTemplate: issue.RowNumber <= 0)).ToArray();
        var visibleGroupCount = Math.Clamp(maxIssues, 0, groups.Length);
        var lines = groups.Take(visibleGroupCount).Select(group =>
        {
            var location = "Template";
            if (!group.Key.IsTemplate)
            {
                var rows = group.Select(issue => issue.RowNumber).Distinct().Order().ToArray();
                location = rows.Length == 1
                    ? $"Row {rows[0]}"
                    : $"Rows {string.Join(", ", rows.Take(5))}";
                if (rows.Length > 5)
                {
                    location += $" (+{rows.Length - 5} more; {rows.Length} affected rows)";
                }
            }

            return $"- {location}, {group.Key.ObjectName} ({group.Key.ObjectType}): {group.Key.Message}";
        }).ToList();
        if (groups.Length > visibleGroupCount)
        {
            lines.Add($"- ...and {groups.Length - visibleGroupCount} more distinct issue(s).");
        }

        return $"Printing is blocked. Resolve the following issues:{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
    }
}
