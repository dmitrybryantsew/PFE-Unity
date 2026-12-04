using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// Every message type the code publishes or subscribes must have a broker registered.
    ///
    /// <para><b>Why this is the highest-value test in the composition root.</b> MessagePipe's VContainer
    /// integration has no open-generic fallback — <c>RegisterMessageBroker&lt;T&gt;</c> is the only thing
    /// that maps <c>IPublisher&lt;T&gt;</c> and <c>ISubscriber&lt;T&gt;</c> onto a broker (verified in
    /// <c>com.cysharp.messagepipe.vcontainer</c>'s <c>ContainerBuilderExtensions</c>). So a message type
    /// that is published and subscribed but never registered is a feature that silently does nothing, and
    /// it has happened: <c>HealMessage</c> shipped without a broker and healing was dead until it was
    /// found by hand. Nothing about that failure is visible in a compile or in any behavioural test —
    /// the code is all there, it just never arrives.</para>
    ///
    /// <para><b>Why a source scan.</b> The alternative is to build the real container and resolve every
    /// publisher, which needs the scene, the resources and a live <c>NetworkManager</c> — offline that
    /// throws before the first assertion. The scan needs nothing but the tree.</para>
    /// </summary>
    [TestFixture]
    public class MessagePipeBrokerCompletenessTests
    {
        /// <summary>
        /// The six pub/sub interfaces MessagePipe exposes per message type. Matching on the suffix rather
        /// than listing them means a future <c>IWhateverPublisher&lt;T&gt;</c> is covered too.
        /// </summary>
        private static readonly Regex PublisherUse =
            new Regex(@"\bI\w*Publisher<([^<>]+)>", RegexOptions.Compiled);

        private static readonly Regex SubscriberUse =
            new Regex(@"\bI\w*Subscriber<([^<>]+)>", RegexOptions.Compiled);

        private static readonly Regex BrokerRegistration =
            new Regex(@"RegisterMessageBroker<([^<>]+)>", RegexOptions.Compiled);

        /// <summary>
        /// Names that are type parameters rather than messages: a generic fixture that declares
        /// <c>IPublisher&lt;T&gt;</c> is not using a message called <c>T</c>.
        /// </summary>
        private static readonly HashSet<string> NotMessages = new HashSet<string>(StringComparer.Ordinal)
        {
            "T", "TMessage", "TKey", "TValue", "TRequest", "TResponse", "TEvent", "TPayload",
        };

        private static string Root => SourceLint.ProjectRoot();

        /// <summary>Every shipped <c>.cs</c> under the two runtime roots — tests included, because a test
        /// that subscribes a message is evidence the message is expected to travel.</summary>
        private static List<string> Sources()
        {
            var sources = new List<string>();
            foreach (string relative in new[] { "Assets/_PFE", "Assets/PfeNet" })
            {
                string dir = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
                Assert.IsTrue(Directory.Exists(dir), "Scan root missing: " + dir);
                foreach (string file in Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories))
                {
                    sources.Add(File.ReadAllText(file));
                }
            }

            return sources;
        }

        /// <summary>The message name a type argument names, whether it is bare or namespace-qualified.
        /// A keyed argument (<c>IPublisher&lt;TKey, TMessage&gt;</c>) resolves to its message half.</summary>
        private static string MessageName(string typeArgument)
        {
            string trimmed = typeArgument.Trim();
            int comma = trimmed.LastIndexOf(',');
            if (comma >= 0) trimmed = trimmed.Substring(comma + 1).Trim();

            int dot = trimmed.LastIndexOf('.');
            if (dot >= 0) trimmed = trimmed.Substring(dot + 1).Trim();

            return trimmed;
        }

        private static HashSet<string> Used(IEnumerable<string> sources)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (string source in sources)
            {
                foreach (Match match in PublisherUse.Matches(source)) used.Add(MessageName(match.Groups[1].Value));
                foreach (Match match in SubscriberUse.Matches(source)) used.Add(MessageName(match.Groups[1].Value));
            }

            used.RemoveWhere(name => name.Length == 0 || NotMessages.Contains(name));
            return used;
        }

        private static HashSet<string> Registered(IEnumerable<string> sources)
        {
            var registered = new HashSet<string>(StringComparer.Ordinal);
            foreach (string source in sources)
            {
                foreach (Match match in BrokerRegistration.Matches(source))
                {
                    registered.Add(MessageName(match.Groups[1].Value));
                }
            }

            return registered;
        }

        private static List<string> Missing(HashSet<string> used, HashSet<string> registered)
        {
            var missing = new List<string>();
            foreach (string name in used)
            {
                if (!registered.Contains(name)) missing.Add(name);
            }

            missing.Sort(StringComparer.Ordinal);
            return missing;
        }

        /// <summary>
        /// The control. A comparison that cannot report a difference would pass on any pair of sets, so
        /// it is exercised on a set that is missing one member on purpose.
        /// </summary>
        [Test]
        public void Control_TheComparisonCanReportAMissingBroker()
        {
            var used = new HashSet<string>(StringComparer.Ordinal) { "Alpha", "Beta" };
            var registered = new HashSet<string>(StringComparer.Ordinal) { "Alpha" };

            Assert.AreEqual(new List<string> { "Beta" }, Missing(used, registered),
                "The comparison cannot report a missing broker, so every assertion below is vacuous.");
        }

        /// <summary>
        /// Positive control on the scan itself: if the regexes stopped matching (a namespace change, a
        /// different interface shape) the two sets would both be empty and the test below would pass
        /// while checking nothing.
        /// </summary>
        [Test]
        public void Control_TheScanReachesRealSources()
        {
            List<string> sources = Sources();
            Assert.That(sources.Count, Is.GreaterThan(200), "The scan root is not the shipping tree.");

            HashSet<string> used = Used(sources);
            HashSet<string> registered = Registered(sources);

            Assert.IsTrue(used.Contains("JumpMessage"), "The scan found no known message use.");
            Assert.IsTrue(registered.Contains("JumpMessage"), "The scan found no known broker registration.");
        }

        [Test]
        public void EveryPublishedOrSubscribedMessageHasABroker()
        {
            List<string> sources = Sources();
            List<string> missing = Missing(Used(sources), Registered(sources));

            Assert.IsEmpty(missing,
                "No broker is registered for: " + string.Join(", ", missing) +
                ". MessagePipe has no open-generic fallback, so a message published without one never " +
                "reaches a subscriber — the feature is dead and nothing else reports it. Add " +
                "`builder.RegisterMessageBroker<T>(pipe);` to the composition root.");
        }
    }
}
