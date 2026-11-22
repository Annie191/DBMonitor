using System.Text;

namespace DBMonitor.Contracts;

public static class SqlTextPrivacy
{
    // SQL is diagnostic data, never executable input. Strip comments and quoted
    // literal contents before serialization; retain identifiers and statement shape.
    public static string Sanitize(string sql, int limit = 1024)
    {
        var result = new StringBuilder();
        for (var i = 0; i < sql.Length && result.Length < limit;)
        {
            if (sql[i] == '\'')
            {
                result.Append("'…'");i++;
                while(i<sql.Length){if(sql[i++]!='\'')continue;if(i<sql.Length&&sql[i]=='\''){i++;continue;}break;}
            }
            else if(i+1<sql.Length&&sql[i]=='-'&&sql[i+1]=='-')
            {while(i<sql.Length&&sql[i]!='\n')i++;result.Append(' ');}
            else if(i+1<sql.Length&&sql[i]=='/'&&sql[i+1]=='*')
            {
                i+=2;var depth=1;
                while(i<sql.Length&&depth>0){if(i+1<sql.Length&&sql[i]=='/'&&sql[i+1]=='*'){depth++;i+=2;}else if(i+1<sql.Length&&sql[i]=='*'&&sql[i+1]=='/'){depth--;i+=2;}else i++;}
                result.Append(' ');
            }
            else if(sql[i]=='"')
            {
                // Double-quoted tokens can be literals under QUOTED_IDENTIFIER OFF.
                result.Append("\"…\"");i++;
                while(i<sql.Length){if(sql[i++]!='"')continue;if(i<sql.Length&&sql[i]=='"'){i++;continue;}break;}
            }
            else if(sql[i]=='[')
            {
                result.Append(sql[i++]);
                while(i<sql.Length&&result.Length<limit){var ch=sql[i++];result.Append(ch);if(ch==']'){if(i<sql.Length&&sql[i]==']'){result.Append(sql[i++]);continue;}break;}}
            }
            else {var ch=sql[i++];if(!char.IsControl(ch)||ch is '\n' or '\r' or '\t')result.Append(ch);}
        }
        return result.ToString()[..Math.Min(result.Length,limit)].Trim();
    }
}
