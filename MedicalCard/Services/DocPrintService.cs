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
                ConvertToPdf(docPaths, pdfPath);
                PrintPdf(pdfPath, printerSettings);
            }
            finally
            {
                File.Delete(pdfPath);
            }
        }

        private void ConvertToPdf(IReadOnlyCollection<string> docPaths, string pdfPath)
        {
            var pdfParts = new List<byte[]>();
            foreach (var path in docPaths)
            {
                var workingCopy = EnsureWorkingCopy(path);
                try
                {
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
