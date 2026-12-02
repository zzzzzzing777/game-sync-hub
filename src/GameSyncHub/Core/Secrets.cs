using System;
using System.Security.Cryptography;

namespace GameSyncHub.Core
{
    public static class Secrets
    {
        /// <summary>Alphabet without 0/O and 1/l/I so passwords survive being read aloud.</summary>
        public const string PasswordAlphabet = "abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        public static string RandomToken(int length, string alphabet = PasswordAlphabet)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (string.IsNullOrEmpty(alphabet)) throw new ArgumentException("alphabet must not be empty", nameof(alphabet));
            byte[] bytes = new byte[length];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            char[] chars = new char[length];
            for (int i = 0; i < length; i++) chars[i] = alphabet[bytes[i] % alphabet.Length];
            return new string(chars);
        }
    }
}
