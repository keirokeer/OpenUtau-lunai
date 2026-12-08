using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using OpenUtau.App.ViewModels;

namespace OpenUtau.App.Controls {
    public partial class ExpSelector : UserControl {
        public static readonly DirectProperty<ExpSelector, int> IndexProperty =
            AvaloniaProperty.RegisterDirect<ExpSelector, int>(
                nameof(Index),
                o => o.Index,
                (o, v) => o.Index = v);

        public int Index {
            get => index;
            set => SetAndRaise(IndexProperty, ref index, value);
        }

        private int index;

        public ExpSelector() {
            InitializeComponent();
            var vm = new ExpSelectorViewModel();
            DataContext = vm;
            vm.Index = Index;
            vm.RequestCloseMenu = () => ExpPickerMenu?.Close();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == IndexProperty) {
                ((ExpSelectorViewModel)DataContext!).Index = Index;
            }
        }

        void OnPointerPressed(object sender, PointerPressedEventArgs e) {
            var point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed) {
                return;
            }
            var vm = (ExpSelectorViewModel)DataContext!;
            vm.OnSelected(true);
            // Pre-ad0e964: only the left ~20px chevron opened the list; the name selected the slot.
            if (point.Position.X <= 20) {
                ExpPickerMenu?.Open(this);
            }
            e.Handled = true;
        }

        public void SelectExp() {
            ((ExpSelectorViewModel)DataContext!).OnSelected(false);
        }
    }
}
