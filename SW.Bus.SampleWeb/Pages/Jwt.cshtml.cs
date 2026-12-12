using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace SW.CqApi.SampleWeb.Pages
{
    public class JwtModel : PageModel
    {
        private readonly IConfiguration configuration;

        public JwtModel(IConfiguration configuration)
        {
            this.configuration = configuration;
        }

        [BindProperty]
        public string Jwt { get; set; }

        public void OnGet()
        {
            // The key comes from configuration (env: Token__Key), the same one Startup validates with.
            // Never put a real key in this repository: it is public.
            var signingKey = configuration["Token:Key"];
            if (string.IsNullOrWhiteSpace(signingKey))
            {
                Jwt = "Set Token:Key (env: Token__Key) to a random secret of at least 32 characters to mint a sample token.";
                return;
            }

            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));
            var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

            var token = new JwtSecurityToken("cqapi",
              "cqapi",
              User.Claims ,
              expires: DateTime.Now.AddMinutes(1400),
              signingCredentials: creds);

            Jwt = new JwtSecurityTokenHandler().WriteToken(token);
        }
    
    }
}
