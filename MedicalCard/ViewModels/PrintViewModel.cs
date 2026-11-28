using MedicalCard.Commands;
using MedicalCard.Models;
using MedicalCard.Services;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;

namespace MedicalCard.ViewModels
{
    public class PrintViewModel : INotifyPropertyChanged
    {
        private readonly Card _selectedCard;
        private readonly string _workingDir;
        private readonly System.Windows.Forms.PrintDialog _printDialog;
        private string[] _templates;

        public bool IsPrinting
        {
            get;
            private set;
        }

        public PrintViewModel(Card card)
        {
            _workingDir = System.Windows.Forms.Application.StartupPath;
            IsPrinting = false;
            ProgressBarVisability = Visibility.Collapsed;
            ButtonVisability = Visibility.Visible;
            _progressBarValue = 0;
            _selectedCard = card;

            var printerSettings = new PrinterSettings
            {
                MinimumPage = 1,
                MaximumPage = 9999,
                FromPage = 1,
                ToPage = 9999
            };
            _printDialog = new System.Windows.Forms.PrintDialog
            {
                AllowPrintToFile = true,
                AllowCurrentPage = false,
                AllowSomePages = true,
                UseEXDialog = true,
                PrinterSettings = printerSettings
            };

            _templateNames = new ObservableCollection<DocTemplate>();

            Directory.CreateDirectory($@"{_workingDir}\templates");
            _templates = Directory.GetFiles($@"{_workingDir}\templates", "*.doc");
            foreach (string filePath in _templates)
            {
                if (!Regex.IsMatch(filePath, @"\[\d\]") || Regex.IsMatch(filePath, @"\[1\]"))
                {
                    // Части [2], [3]... в списке не показываются. Часть [1] разбитого документа
                    // отображается с чистым именем - без суффикса "[1]"
                    var displayName = Regex.Replace(Path.GetFileName(filePath), @"\s*\[1\](?=\.)", "");
                    _templateNames.Add(new DocTemplate(filePath, displayName: displayName));
                }
            }

            var sorted = from name in _templateNames
                         orderby name.FileName
                         select name;
            _templateNames = new ObservableCollection<DocTemplate>(sorted);
        }

        private ObservableCollection<DocTemplate> _templateNames;
        public ObservableCollection<DocTemplate> TemplateNames
        {
            get => _templateNames;
            set
            {
                _templateNames = value;
                OnPropetryChanged(nameof(TemplateNames));
            }
        }

        private Visibility _buttonVisability = Visibility.Visible;
        public Visibility ButtonVisability
        {
            get => _buttonVisability;
            set
            {
                _buttonVisability = value;
                OnPropetryChanged(nameof(ButtonVisability));
            }
        }

        private Visibility _progressBarVisability = Visibility.Collapsed;
        public Visibility ProgressBarVisability
        {
            get => _progressBarVisability;
            set
            {
                _progressBarVisability = value;
                OnPropetryChanged(nameof(ProgressBarVisability));
            }
        }

        private double _progressBarValue;
        public double ProgressBarValue
        {
            get => _progressBarValue;
            set
            {
                _progressBarValue = value;
                OnPropetryChanged(nameof(ProgressBarValue));
            }
        }

        private RelayCommand _printCommand;
        public RelayCommand PrintCommand
        {
            get
            {
                return _printCommand ??
                    (_printCommand = new RelayCommand(obj =>
                    {
                        var documentsCount = _templateNames.Count(x => x.IsActive);
                        if (documentsCount == 0)
                        {
                            System.Windows.MessageBox.Show("Нет выбранных файлов!");
                            return;
                        }

                        if (_printDialog.ShowDialog() != DialogResult.OK)
                        {
                            return;
                        }

                        var printService = new DocPrintService(_selectedCard);
                        var printerSettings = _printDialog.PrinterSettings;

                        var progressBarStep = 100 / (double)documentsCount;
                        IsPrinting = true;
                        _progressBarValue = 0;
                        ButtonVisability = Visibility.Collapsed;
                        ProgressBarVisability = Visibility.Visible;
                        Task.Factory.StartNew(() =>
                        {
                            foreach (DocTemplate template in _templateNames)
                            {
                                if (!IsPrinting)
                                {
                                    break;
                                }

                                if (template.IsActive)
                                {
                                    var docs = Directory.GetFiles($@"{_workingDir}\templates", $"{Path.GetFileNameWithoutExtension(template.FilePath)}*");

                                    var sorted = (from name in docs
                                                  orderby name
                                                  select name).ToArray();

                                    try
                                    {
                                        printService.Print(sorted, printerSettings);
                                        ProgressBarValue += progressBarStep;
                                    }
                                    catch (Exception e)
                                    {
                                        System.Windows.MessageBox.Show($"Не удалось напечатать файл: {template.FileName}\n\n{e.Message}", "Ошибка печати!");
                                        Log.Write(e.ToString());
                                    }
                                }
                            }
                            IsPrinting = false;
                            ProgressBarValue = 0;
                            ButtonVisability = Visibility.Visible;
                            ProgressBarVisability = Visibility.Collapsed;
                        });


                    }));
            }
        }

        private RelayCommand _cancelCommand;
        public RelayCommand CancelCommand
        {
            get
            {
                return _cancelCommand ??
                    (_cancelCommand = new RelayCommand(obj =>
                    {
                        IsPrinting = false;
                    }));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public void OnPropetryChanged([CallerMemberName] string prop = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }
    }
}
