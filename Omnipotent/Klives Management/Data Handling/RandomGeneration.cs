using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Omnipotent.Data_Handling
{
    public class RandomGeneration
    {
        public static string GenerateRandomLengthOfNumbers(int length)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < length; i++)
            {
                // Upper bound is exclusive: 10 gives every digit 0-9.
                sb.Append(System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 10));
            }
            return sb.ToString();
        }
    }
}
