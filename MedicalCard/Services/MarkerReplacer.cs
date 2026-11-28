using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace MedicalCard.Services
{
    /// <summary>
    /// Замена маркеров вида {fio} в DOCX-документе данными.
    /// Устойчива к разбиению маркера на несколько текстовых фрагментов (runs),
    /// которое редактор Word делает сам при наборе и проверке правописания.
    /// </summary>
    public static class MarkerReplacer
    {
        /// <summary>Заменяет маркеры в теле документа, таблицах, надписях и колонтитулах.</summary>
        public static void ReplaceAll(string docxPath, IEnumerable<KeyValuePair<string, string>> markers)
        {
            using (var document = WordprocessingDocument.Open(docxPath, true))
            {
                ReplaceAll(document, markers);
            }
        }

        public static void ReplaceAll(WordprocessingDocument document, IEnumerable<KeyValuePair<string, string>> markers)
        {
            // Длинные маркеры заменяются первыми, чтобы короткий не «съел» часть длинного
            var sorted = markers.OrderByDescending(m => m.Key.Length).ToArray();

            ReplaceInPart(document.MainDocumentPart, sorted);
            var main = document.MainDocumentPart;
            if (main != null)
            {
                foreach (var header in main.HeaderParts)
                {
                    ReplaceInPart(header, sorted);
                }
                foreach (var footer in main.FooterParts)
                {
                    ReplaceInPart(footer, sorted);
                }
            }
        }

        private static void ReplaceInPart(OpenXmlPart part, KeyValuePair<string, string>[] markers)
        {
            var root = part?.RootElement;
            if (root == null)
            {
                return;
            }

            foreach (var paragraph in root.Descendants<Paragraph>())
            {
                ReplaceInParagraph(paragraph, markers);
            }
        }

        private static void ReplaceInParagraph(Paragraph paragraph, KeyValuePair<string, string>[] markers)
        {
            // Только текстовые элементы w:t в порядке следования; табуляции и переводы строк
            // считаются границами - маркер не может их пересекать
            var textElements = paragraph.Descendants<Text>().ToList();
            if (textElements.Count == 0)
            {
                return;
            }

            foreach (var marker in markers)
            {
                var buffer = BuildBuffer(textElements);
                int index = buffer.IndexOf(marker.Key, StringComparison.Ordinal);
                int safetyCounter = 0;
                while (index >= 0)
                {
                    ApplyReplacement(textElements, index, marker.Key.Length, marker.Value);

                    buffer = BuildBuffer(textElements);
                    index = buffer.IndexOf(marker.Key, StringComparison.Ordinal);

                    if (++safetyCounter > 100)
                    {
                        break; // защита от зацикливания
                    }
                }
            }
        }

        private static string BuildBuffer(List<Text> textElements)
        {
            var sb = new StringBuilder();
            foreach (var text in textElements)
            {
                sb.Append(text.Text);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Заменяет диапазон [index, index+length) в объединённом тексте параграфа,
        /// корректно распределяя результат по нескольким элементам w:t.
        /// Форматирование окружающих фрагментов сохраняется.
        /// </summary>
        private static void ApplyReplacement(List<Text> textElements, int index, int length, string value)
        {
            int rangeEnd = index + length;
            int offset = 0;
            bool firstAffected = true;

            foreach (var text in textElements)
            {
                string content = text.Text ?? string.Empty;
                int start = offset;
                int end = offset + content.Length;
                offset = end;

                if (end <= index || start >= rangeEnd)
                {
                    continue; // фрагмент вне диапазона замены
                }

                int overlapStart = Math.Max(start, index);
                int overlapEnd = Math.Min(end, rangeEnd);
                string before = content.Substring(0, overlapStart - start);
                string after = content.Substring(overlapEnd - start);

                if (firstAffected)
                {
                    SetText(text, before + value + after);
                    firstAffected = false;
                }
                else
                {
                    SetText(text, after);
                }
            }
        }

        private static void SetText(Text textElement, string value)
        {
            textElement.Text = value;
            // Пробелы по краям сохраняются только с этим флагом
            if (value.Length > 0 && (value[0] == ' ' || value[value.Length - 1] == ' '))
            {
                textElement.Space = SpaceProcessingModeValues.Preserve;
            }
        }
    }
}
