using DocSharp.Renderer;
using MedicalCard.Models;
using PdfiumViewer;
using System;
using System.Collections.Generic;
using System.Drawing.Printing;
using System.Globalization;
using System.IO;
using System.Linq;

namespace MedicalCard.Services
{
    /// <summary>
    /// Печать документов Word (.doc/.docx) без установленного Microsoft Word.
    /// Стек полностью бесплатный, без лицензий и регистрации:
    /// 1) маркеры вида {fio} заменяются данными пациента (OpenXML SDK, MarkerReplacer);
    /// 2) документ конвертируется в PDF движком DocSharp (MIT);
    /// 3) части одного шаблона склеиваются в один PDF (PdfSharp, MIT);
    /// 4) PDF печатается на принтер напрямую через PDFium (Apache 2.0).
    /// Ограничений по количеству страниц нет.
    /// </summary>
    public class DocPrintService
    {
        private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        private readonly Card _selectedCard;

        public DocPrintService(Card selectedCard)
        {
            _selectedCard = selectedCard;
        }

        /// <summary>
        /// Печатает документы на принтер, выбранный в printerSettings.
        /// Части одного шаблона («имя файла» [1], [2]...) печатаются одним заданием со сквозной нумерацией страниц.
        /// </summary>
        public void Print(IReadOnlyCollection<string> docPaths, PrinterSettings printerSettings)
        {
            if (docPaths == null || docPaths.Count == 0)
            {
                throw new ArgumentException("Список файлов для печати пуст.");
            }

            var pdfPath = Path.Combine(Path.GetTempPath(), $"MedicalCard_{Guid.NewGuid():N}.pdf");
            try
            {
                ConvertToPdfFile(docPaths, pdfPath);
                PrintPdf(pdfPath, printerSettings);
            }
            finally
            {
                File.Delete(pdfPath);
            }
        }

        /// <summary>
        /// Преобразует документы (с заменой маркеров) в один PDF-файл по пути pdfPath.
        /// </summary>
        public void ConvertToPdfFile(IReadOnlyCollection<string> docPaths, string pdfPath)
        {
            var pdfParts = new List<byte[]>();
            foreach (var path in docPaths)
            {
                var workingCopy = EnsureWorkingCopy(path);
                try
                {
                    NormalizeForRendering(workingCopy);
                    ReplaceMarkers(workingCopy);

                    var renderer = new DocxRenderer();
                    using (var pdfStream = new MemoryStream())
                    {
                        renderer.SaveAsPdf(workingCopy, pdfStream);
                        pdfParts.Add(pdfStream.ToArray());
                    }
                }
                catch (Exception e)
                {
                    var hint = Path.GetExtension(path).Equals(".doc", StringComparison.OrdinalIgnoreCase)
                        ? "Пересохраните шаблон в Microsoft Word как .docx и повторите печать."
                        : "Файл повреждён или содержит неподдерживаемые элементы - пересохраните его в Microsoft Word.";
                    throw new InvalidOperationException($"Не удалось преобразовать шаблон «{Path.GetFileName(path)}» в PDF. {hint}\n\n{e.Message}", e);
                }
                finally
                {
                    File.Delete(workingCopy);
                }
            }

            MergePdfs(pdfParts, pdfPath);
        }

        /// <summary>
        /// Создаёт временную рабочую копию шаблона: оригиналы никогда не изменяются.
        /// Старые бинарные .doc конвертируются в .docx через FreeSpire.Doc
        /// (бесплатная редакция; на конвертацию формата лимита страниц нет).
        /// </summary>
        private static string EnsureWorkingCopy(string path)
        {
            var tempDocx = Path.Combine(Path.GetTempPath(), $"MedicalCard_{Guid.NewGuid():N}.docx");

            if (Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(path, tempDocx, true);
                return tempDocx;
            }

            var document = new Spire.Doc.Document();
            try
            {
                document.LoadFromFile(path);
                document.SaveToFile(tempDocx, Spire.Doc.FileFormat.Docx);
            }
            finally
            {
                document.Close();
            }
            return tempDocx;
        }

        /// <summary>
        /// Нормализация рабочей копии документа под движок рендеринга:
        /// 1) у строк таблиц без явного правила высоты движок считает высоту фиксированной:
        ///    если содержимое не помещается, печать падает ("conflicting size constraints")
        ///    или зацикливается при вертикальном объединении ячеек - задаём hRule="atLeast", как печатает Word;
        /// 2) таблицы шире полосы набора ужимаются пропорционально до ширины страницы;
        /// 3) из неиспользуемых стилей удаляются границы абзацев (pBdr) - их разрешение
        ///    ломает конвертер (элемент вставляется в дерево дважды).
        /// </summary>
        private static void NormalizeForRendering(string docxPath)
        {
            using (var document = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(docxPath, true))
            {
                var main = document.MainDocumentPart;
                if (main == null)
                {
                    return;
                }

                NormalizeRowHeights(main);
                foreach (var header in main.HeaderParts)
                {
                    NormalizeRowHeights(header);
                }
                foreach (var footer in main.FooterParts)
                {
                    NormalizeRowHeights(footer);
                }

                var contentWidth = GetMinContentWidth(main.Document);
                UnwrapOversizedTables(main.Document, contentWidth);
                ShrinkOversizedTables(main.Document, contentWidth);
                StripStyleParagraphBorders(main.StyleDefinitionsPart);
            }
        }

        /// <summary>
        /// Таблицы шире полосы набора более чем в два раза разворачиваются в своё содержимое:
        /// это таблицы-обёртки из конвертеров, их единственная строка часто содержит
        /// полностраничное содержимое (например, скан-форму с привязанными текстбоксами).
        /// Строку выше страницы движок напечатать не может, а абзацы - могут.
        /// </summary>
        private static void UnwrapOversizedTables(DocumentFormat.OpenXml.Wordprocessing.Document document, int contentWidth)
        {
            foreach (var table in document.Descendants<DocumentFormat.OpenXml.Wordprocessing.Table>().ToList())
            {
                var tableWidth = table.Descendants<DocumentFormat.OpenXml.Wordprocessing.TableWidth>().FirstOrDefault();
                if (tableWidth?.Width?.Value == null ||
                    !int.TryParse(tableWidth.Width.Value, out var tableWidthValue) ||
                    tableWidthValue <= contentWidth * 2)
                {
                    continue;
                }

                var inner = new List<DocumentFormat.OpenXml.OpenXmlElement>();
                foreach (var cell in table.Descendants<DocumentFormat.OpenXml.Wordprocessing.TableCell>())
                {
                    foreach (var child in cell.ChildElements)
                    {
                        if (child.LocalName != "tcPr")
                        {
                            child.Remove(); // отвязываем от ячейки, иначе вставка бросит исключение
                            inner.Add(child);
                        }
                    }
                }

                var parent = table.Parent;
                if (parent == null)
                {
                    continue;
                }

                var previous = table.PreviousSibling();
                parent.RemoveChild(table);
                foreach (var element in inner)
                {
                    if (previous == null)
                    {
                        parent.InsertAt(element, 0);
                    }
                    else
                    {
                        previous.InsertAfterSelf(element);
                    }
                    previous = element;
                }
            }
        }

        private static void NormalizeRowHeights(DocumentFormat.OpenXml.Packaging.OpenXmlPart part)
        {
            var root = part?.RootElement;
            if (root == null)
            {
                return;
            }

            foreach (var rowHeight in root.Descendants<DocumentFormat.OpenXml.Wordprocessing.TableRowHeight>())
            {
                if (rowHeight.HeightType == null)
                {
                    rowHeight.HeightType = DocumentFormat.OpenXml.Wordprocessing.HeightRuleValues.AtLeast;
                }
            }

            // Прямые границы абзацев, у которых все границы выключены (val="none"):
            // конвертер спотыкается на них, а визуально они ни на что не влияют
            foreach (var paragraphBorders in root.Descendants<DocumentFormat.OpenXml.Wordprocessing.ParagraphBorders>())
            {
                var children = paragraphBorders.ChildElements;
                if (children.Count > 0 && children.All(b => b.OuterXml.Contains("w:val=\"none\"")))
                {
                    paragraphBorders.Remove();
                }
            }
        }

        /// <summary>Минимальная ширина полосы набора по всем секциям документа, в twips.</summary>
        private static int GetMinContentWidth(DocumentFormat.OpenXml.Wordprocessing.Document document)
        {
            int min = int.MaxValue;
            foreach (var section in document.Descendants<DocumentFormat.OpenXml.Wordprocessing.SectionProperties>())
            {
                var pageSize = section.GetFirstChild<DocumentFormat.OpenXml.Wordprocessing.PageSize>();
                var margin = section.GetFirstChild<DocumentFormat.OpenXml.Wordprocessing.PageMargin>();
                if (pageSize?.Width?.Value != null && margin != null)
                {
                    int width = (int)(pageSize.Width.Value - (margin.Left?.Value ?? 0) - (margin.Right?.Value ?? 0));
                    if (width > 0 && width < min)
                    {
                        min = width;
                    }
                }
            }
            return min == int.MaxValue ? 9962 : min; // 9962 - ширина А4 с полями по умолчанию
        }

        private static void ShrinkOversizedTables(DocumentFormat.OpenXml.Wordprocessing.Document document, int contentWidth)
        {
            foreach (var table in document.Descendants<DocumentFormat.OpenXml.Wordprocessing.Table>())
            {
                var tableWidth = table.Descendants<DocumentFormat.OpenXml.Wordprocessing.TableWidth>().FirstOrDefault();
                if (tableWidth?.Width?.Value == null || !int.TryParse(tableWidth.Width.Value, out var tableWidthValue) || tableWidthValue <= contentWidth)
                {
                    continue;
                }

                double scale = (double)contentWidth / tableWidthValue;
                tableWidth.Width.Value = ((int)Math.Round(tableWidthValue * scale)).ToString();
                foreach (var column in table.Descendants<DocumentFormat.OpenXml.Wordprocessing.GridColumn>())
                {
                    if (column.Width?.Value != null && int.TryParse(column.Width.Value, out var columnValue))
                    {
                        column.Width.Value = ((int)Math.Round(columnValue * scale)).ToString();
                    }
                }
                foreach (var cellWidth in table.Descendants<DocumentFormat.OpenXml.Wordprocessing.TableCellWidth>())
                {
                    if (cellWidth.Width?.Value != null && int.TryParse(cellWidth.Width.Value, out var cellValue))
                    {
                        cellWidth.Width.Value = ((int)Math.Round(cellValue * scale)).ToString();
                    }
                }
            }
        }

        /// <summary>
        /// Удаляет границы абзацев (pBdr) из стилей: конвертер спотыкается на них
        /// (элемент вставляется в дерево дважды). По скану всех шаблонов клиники
        /// ни один используемый стиль не задаёт границы абзацев, поэтому удаление безопасно.
        /// </summary>
        private static void StripStyleParagraphBorders(DocumentFormat.OpenXml.Packaging.StyleDefinitionsPart stylesPart)
        {
            var stylesRoot = stylesPart?.Styles;
            if (stylesRoot == null)
            {
                return;
            }

            foreach (var borders in stylesRoot.Descendants<DocumentFormat.OpenXml.Wordprocessing.ParagraphBorders>())
            {
                borders.Remove();
            }
        }

        /// <summary>
        /// Заменяет маркеры вида {fio} данными выбранной карты пациента.
        /// </summary>
        private void ReplaceMarkers(string docxPath)
        {
            DateTime birthDay;
            DateTime.TryParseExact(_selectedCard.BirthDay, new string[] { "dd.MM.yyyy", "d.M.yyyy" }, DateTimeFormatInfo.InvariantInfo, DateTimeStyles.None, out birthDay);

            var markers = new[]
            {
                new KeyValuePair<string, string>("{fio}", _selectedCard.Fio ?? string.Empty),
                new KeyValuePair<string, string>("{shortfio}", _selectedCard.GetShortFIO() ?? string.Empty),
                new KeyValuePair<string, string>("{sex}", _selectedCard.Sex.ToString()),
                new KeyValuePair<string, string>("{birthDay}", _selectedCard.BirthDay ?? string.Empty),
                new KeyValuePair<string, string>("{address}", _selectedCard.Address ?? string.Empty),
                new KeyValuePair<string, string>("{phone}", _selectedCard.Phone ?? string.Empty),
                new KeyValuePair<string, string>("{countryType}", _selectedCard.CountryType.ToString()),
                new KeyValuePair<string, string>("{passport}", _selectedCard.Passport ?? string.Empty),
                new KeyValuePair<string, string>("{nowd}", DateTime.Now.Day.ToString()),
                new KeyValuePair<string, string>("{nowM}", DateTime.Now.Month.ToString()),
                new KeyValuePair<string, string>("{nowMMMM}", DateTime.Now.ToString("MMMM")),
                new KeyValuePair<string, string>("{nowyear}", DateTime.Now.ToString("yyyy")),
                new KeyValuePair<string, string>("{Bd}", birthDay.Day.ToString()),
                new KeyValuePair<string, string>("{BM}", birthDay.Month.ToString()),
                new KeyValuePair<string, string>("{BMMMM}", birthDay.ToString("MMMM")),
                new KeyValuePair<string, string>("{Byear}", birthDay.ToString("yyyy"))
            };

            MarkerReplacer.ReplaceAll(docxPath, markers);
        }

        /// <summary>
        /// Склеивает PDF частей в один файл (PdfSharp). Для одной части просто сохраняет её на диск.
        /// </summary>
        private static void MergePdfs(IReadOnlyList<byte[]> parts, string outputPath)
        {
            if (parts.Count == 1)
            {
                File.WriteAllBytes(outputPath, parts[0]);
                return;
            }

            var output = new PdfSharp.Pdf.PdfDocument();
            try
            {
                foreach (var part in parts)
                {
                    using (var stream = new MemoryStream(part))
                    {
                        var input = PdfSharp.Pdf.IO.PdfReader.Open(stream, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                        for (int i = 0; i < input.PageCount; i++)
                        {
                            output.AddPage(input.Pages[i]);
                        }
                    }
                }
                output.Save(outputPath);
            }
            finally
            {
                output.Close();
            }
        }

        private void PrintPdf(string pdfPath, PrinterSettings printerSettings)
        {
            // Копия настроек, чтобы не испортить выбранные пользователем настройки для следующих документов
            var settings = (PrinterSettings)printerSettings.Clone();

            using (var pdfDocument = PdfiumViewer.PdfDocument.Load(pdfPath))
            {
                var pageCount = pdfDocument.PageCount;

                if (settings.FromPage > pageCount)
                {
                    throw new InvalidOperationException($"Выбранный диапазон страниц ({settings.FromPage}-{settings.ToPage}) выходит за границы документа ({pageCount} стр.)");
                }
                if (settings.ToPage > pageCount)
                {
                    settings.ToPage = pageCount;
                }

                using (var printDocument = pdfDocument.CreatePrintDocument())
                {
                    printDocument.PrinterSettings = settings;
                    printDocument.Print();
                }
            }
        }
    }
}
