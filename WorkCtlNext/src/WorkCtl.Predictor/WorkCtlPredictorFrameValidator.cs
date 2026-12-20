using System.Text.Json;

/// <summary>
/// Zero-SMA-dependency strict IPC response frame validator for WorkCtl.Predictor (R8.2A A0-03).
/// Kept in its own static class without System.Management.Automation references so unit tests
/// can directly verify the production predictor assembly without bundling System.Management.Automation.dll.
/// </summary>
public static class WorkCtlPredictorFrameValidator
{
    public static bool ValidateResponseFrame(
        ReadOnlySpan<byte> utf8Bytes,
        string expectedRequestId,
        string expectedSessionId,
        long expectedContextGeneration,
        long minObservedContextGeneration,
        out bool isOk,
        out long observedContextGeneration)
    {
        isOk = false;
        observedContextGeneration = 0;

        if (utf8Bytes.IsEmpty || string.IsNullOrEmpty(expectedRequestId) || string.IsNullOrEmpty(expectedSessionId))
            return false;

        try
        {
            var reader = new Utf8JsonReader(utf8Bytes, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;

            int okCount = 0;
            int reqIdCount = 0;
            int dataCount = 0;
            int sessionIdCount = 0;
            int genCount = 0;

            bool okVal = false;
            bool dataIsObject = false;
            string? respReqId = null;
            string? respSessionId = null;
            long respGen = 0;
            bool respGenValid = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
                {
                    if (reader.ValueTextEquals("ok"u8))
                    {
                        okCount++;
                        if (okCount > 1 || !reader.Read())
                            return false;
                        if (reader.TokenType == JsonTokenType.True)
                            okVal = true;
                        else if (reader.TokenType == JsonTokenType.False)
                            okVal = false;
                        else
                            return false;
                    }
                    else if (reader.ValueTextEquals("requestId"u8))
                    {
                        reqIdCount++;
                        if (reqIdCount > 1 || !reader.Read() || reader.TokenType != JsonTokenType.String)
                            return false;
                        respReqId = reader.GetString();
                        if (string.IsNullOrEmpty(respReqId) || !string.Equals(respReqId, expectedRequestId, StringComparison.Ordinal))
                            return false;
                    }
                    else if (reader.ValueTextEquals("data"u8))
                    {
                        dataCount++;
                        if (dataCount > 1 || !reader.Read())
                            return false;

                        if (reader.TokenType == JsonTokenType.StartObject)
                        {
                            dataIsObject = true;
                            int dataObjectDepth = reader.CurrentDepth;
                            while (reader.Read())
                            {
                                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == dataObjectDepth)
                                    break;

                                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == dataObjectDepth + 1)
                                {
                                    if (reader.ValueTextEquals("sessionId"u8))
                                    {
                                        sessionIdCount++;
                                        if (sessionIdCount > 1 || !reader.Read() || reader.TokenType != JsonTokenType.String)
                                            return false;
                                        respSessionId = reader.GetString();
                                    }
                                    else if (reader.ValueTextEquals("contextGeneration"u8))
                                    {
                                        genCount++;
                                        if (genCount > 1 || !reader.Read() || reader.TokenType != JsonTokenType.Number)
                                            return false;
                                        respGenValid = reader.TryGetInt64(out respGen) && respGen > 0;
                                    }
                                    else
                                    {
                                        if (!reader.Read())
                                            return false;
                                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                            reader.Skip();
                                    }
                                }
                            }
                        }
                        else if (reader.TokenType == JsonTokenType.StartArray)
                        {
                            reader.Skip();
                        }
                    }
                    else
                    {
                        if (!reader.Read())
                            return false;
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                            reader.Skip();
                    }
                }
                else if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0)
                {
                    break;
                }
            }

            // Reject trailing tokens or unconsumed malformed bytes
            if (reader.Read())
                return false;

            if (okCount != 1)
                return false;

            isOk = okVal;

            // Explicit error envelopes (ok == false) are preserved without requiring data.sessionId/contextGeneration,
            // while still enforcing requestId match when present.
            if (!okVal)
            {
                if (reqIdCount == 1 && !string.Equals(respReqId, expectedRequestId, StringComparison.Ordinal))
                    return false;
                return true;
            }

            // Success envelopes (ok == true) strictly require exact requestId, data object,
            // exact data.sessionId, and valid positive data.contextGeneration.
            if (reqIdCount != 1 || !string.Equals(respReqId, expectedRequestId, StringComparison.Ordinal))
                return false;

            if (dataCount != 1 || !dataIsObject)
                return false;

            if (sessionIdCount != 1 || string.IsNullOrEmpty(respSessionId) ||
                !string.Equals(respSessionId, expectedSessionId, StringComparison.Ordinal))
                return false;

            if (genCount != 1 || !respGenValid || respGen <= 0)
                return false;

            if (expectedContextGeneration > 0)
            {
                if (respGen != expectedContextGeneration)
                    return false;
            }
            else if (minObservedContextGeneration > 0 && respGen < minObservedContextGeneration)
            {
                return false;
            }

            observedContextGeneration = respGen;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
