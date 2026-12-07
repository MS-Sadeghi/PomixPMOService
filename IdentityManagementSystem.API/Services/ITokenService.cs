using IdentityManagementSystem.API.Models;
using System.Threading.Tasks;

namespace IdentityManagementSystem.API.Services
{
    public interface ITokenService
    {
        Task<object> GenerateTokensAsync(User user, bool isSso = false);
        Task<RefreshToken?> GetRefreshTokenAsync(string refreshToken);
        Task<object> RevokeRefreshTokenAsync(string refreshToken);
    }
}