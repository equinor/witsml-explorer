using System;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;

namespace WitsmlExplorer.Api.Middleware
{
    public static class EtpConnectionUnavailable
    {
        public static bool IsUnavailable(Exception exception)
        {
            if (exception == null)
                return false;

            return exception is EtpEndpointNotConfiguredException
                   || exception is HttpRequestException
                   || exception is SocketException
                   || exception is WebSocketException
                   || exception is IOException
                   || exception is TimeoutException
                   || exception is AuthenticationException
                   || IsUnavailable(exception.InnerException);
        }
    }
}
