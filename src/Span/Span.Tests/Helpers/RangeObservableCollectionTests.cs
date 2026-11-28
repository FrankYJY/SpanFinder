using System;
using System.Collections.Specialized;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Span.Helpers;

namespace Span.Tests.Helpers
{
    [TestClass]
    public class RangeObservableCollectionTests
    {
        [TestMethod]
        public void AddRange_AddsAllItems_WithSingleResetNotification()
        {
            var collection = new RangeObservableCollection<int>();
            int notifications = 0;
            NotifyCollectionChangedAction? action = null;

            collection.CollectionChanged += (_, e) =>
            {
                notifications++;
                action = e.Action;
            };

            collection.AddRange(new[] { 1, 2, 3, 4, 5 });

            Assert.AreEqual(5, collection.Count);
            Assert.AreEqual(1, notifications, "항목마다 알림이 발생하면 대량 전송에서 UI가 멈춘다.");
            Assert.AreEqual(NotifyCollectionChangedAction.Reset, action);
        }

        [TestMethod]
        public void AddRange_Empty_DoesNotNotify()
        {
            var collection = new RangeObservableCollection<string>();
            bool notified = false;
            collection.CollectionChanged += (_, _) => notified = true;

            collection.AddRange(Array.Empty<string>());

            Assert.AreEqual(0, collection.Count);
            Assert.IsFalse(notified);
        }
    }
}
