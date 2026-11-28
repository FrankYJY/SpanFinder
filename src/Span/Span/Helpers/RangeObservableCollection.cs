using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

namespace Span.Helpers
{
    /// <summary>
    /// 여러 항목을 한 번의 Reset 알림으로 추가하는 ObservableCollection.
    /// 수천 개 파일을 전송 큐에 넣을 때 항목마다 UI 갱신이 발생하는 것을 막는다.
    /// </summary>
    public sealed class RangeObservableCollection<T> : ObservableCollection<T>
    {
        public void AddRange(IEnumerable<T> items)
        {
            if (items == null) throw new ArgumentNullException(nameof(items));

            var list = items as IList<T> ?? items.ToList();
            if (list.Count == 0) return;

            foreach (var item in list)
                Items.Add(item);

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Reset));
        }
    }
}
