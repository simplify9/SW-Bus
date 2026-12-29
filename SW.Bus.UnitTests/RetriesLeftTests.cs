using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SW.Bus.UnitTests
{
    /// <summary>
    /// How many retries a delivery has left is read from a header anyone who can publish can write.
    /// Whatever it holds, reading it gives a number from zero to the configured count and never throws:
    /// an exception here left the delivery neither acknowledged nor rejected, holding the queue.
    /// </summary>
    [TestClass]
    public class RetriesLeftTests
    {
        static Dictionary<string, object> Headers(object xDeath) => new() { ["x-death"] = xDeath };

        static List<object> Deaths(object count) => new() { new Dictionary<string, object> { ["count"] = count, ["queue"] = "q" } };

        [TestMethod]
        public void A_first_delivery_has_them_all()
        {
            Assert.AreEqual(5, ConsumerRunner.RetriesLeft(null, 5));
            Assert.AreEqual(5, ConsumerRunner.RetriesLeft(new Dictionary<string, object>(), 5));
        }

        [TestMethod]
        public void Each_death_the_broker_counted_takes_one()
        {
            Assert.AreEqual(4, ConsumerRunner.RetriesLeft(Headers(Deaths(1L)), 5));
            Assert.AreEqual(1, ConsumerRunner.RetriesLeft(Headers(Deaths(4L)), 5));
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(Deaths(5L)), 5));
            Assert.AreEqual(3, ConsumerRunner.RetriesLeft(Headers(Deaths(2)), 5));
        }

        [TestMethod]
        public void More_deaths_than_retries_leaves_none_rather_than_a_negative_number()
        {
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(Deaths(6L)), 5));
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(Deaths((long)int.MaxValue)), 5));
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(Deaths(long.MaxValue)), 5));
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(Deaths(1L)), 0));
        }

        [TestMethod]
        public void A_header_that_cannot_be_read_leaves_none_and_does_not_throw()
        {
            // No count in the first entry.
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(new List<object> { new Dictionary<string, object> { ["queue"] = "q" } }), 5));
            // A count no retry could have reached.
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(Deaths(long.MinValue)), 5));
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(Deaths(-1L)), 5));
            // Not a number, not an entry, nothing in the list.
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(Deaths("3")), 5));
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(Deaths(null)), 5));
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(new List<object> { "x" }), 5));
            Assert.AreEqual(0, ConsumerRunner.RetriesLeft(Headers(new List<object>()), 5));
        }

        [TestMethod]
        public void A_header_of_another_shape_is_not_the_broker_s_and_is_ignored_as_before()
        {
            Assert.AreEqual(5, ConsumerRunner.RetriesLeft(Headers("not a list"), 5));
            Assert.AreEqual(5, ConsumerRunner.RetriesLeft(Headers(null), 5));
        }
    }
}
