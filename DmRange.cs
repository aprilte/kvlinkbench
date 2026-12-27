using System;
using System.Collections.Generic;

namespace PlcReadBench
{
    /// <summary>RDS 1件分の読み出し範囲。Countは.D(2ワード)単位の件数</summary>
    internal readonly record struct ReadRequest(int FirstWord, int Count);

    /// <summary>1試行で読む範囲(DM0～19999)と、そのセッションへの分割。</summary>
    internal static class DmRange
    {
        public const int TotalWords = 20000;
        public const int MaxSessions = 10;
        private const int WordsPerValue = 2;       // .Dは1件=2ワード
        private const int MaxValuesPerRequest = 500; // .Dの1回の上限

        /// <summary>
        /// 連続した番地で等分し、セッションごとの要求の一覧を返す。
        /// .Dが2ワードのため分割は2ワード単位で行い、端数は最後のセッションが受け持つ。
        /// </summary>
        public static ReadRequest[][] Split(int sessions)
        {
            const int totalValues = TotalWords / WordsPerValue;
            int perSession = totalValues / sessions;
            var result = new ReadRequest[sessions][];
            for (int s = 0; s < sessions; s++)
            {
                int first = s * perSession;
                int end = s == sessions - 1 ? totalValues : first + perSession;
                var requests = new List<ReadRequest>();
                for (int v = first; v < end; v += MaxValuesPerRequest)
                {
                    requests.Add(new ReadRequest(v * WordsPerValue, Math.Min(MaxValuesPerRequest, end - v)));
                }
                result[s] = requests.ToArray();
            }
            return result;
        }
    }
}
