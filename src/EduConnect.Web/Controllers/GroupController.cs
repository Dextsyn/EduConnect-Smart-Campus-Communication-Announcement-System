using EduConnect.Web.Data;
using EduConnect.Web.Models;
using EduConnect.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EduConnect.Web.Controllers
{
    public class GroupController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IContentModerationService _moderation;

        public GroupController(ApplicationDbContext context, IContentModerationService moderation)
        {
            _context = context;
            _moderation = moderation;
        }

        private bool IsLoggedIn() =>
            HttpContext.Session.GetString("UserID") != null;

        private int GetUserID() =>
            int.Parse(HttpContext.Session.GetString("UserID")!);

        private bool IsStudent() =>
            HttpContext.Session.GetString("RoleName") == RoleNames.Student;

        // Forbid() needs an authentication scheme, which this app does not
        // register, so it would throw; refuse with a message instead.
        private IActionResult StudentsOnly()
        {
            TempData["Error"] = "Only students can create or join groups.";
            return RedirectToAction(nameof(Index));
        }

        private static readonly HashSet<string> _allowedCategories = new()
        {
            "Study Group", "Project Team", "Research",
            "Hobby & Arts", "Sports & Fitness", "Tech & Gaming",
            "Volunteer & Advocacy", "Culture & Faith"
        };

        // A student may run one live group at a time. Dissolved groups do not
        // count: dissolving frees the slot, otherwise winding up a finished
        // group would lock the student out of ever starting another. Neither
        // does an expired group still waiting for the hourly sweep.
        private Task<Group?> FindActiveCreatedGroupAsync(int userId) =>
            _context.Groups.FirstOrDefaultAsync(
                g => g.CreatorID == userId && g.Status != "Dissolved"
                    && (g.ChatExpiresAt == null || g.ChatExpiresAt > DateTime.UtcNow));

        // Every group's chat lives one week from creation, Open or Full;
        // joining or leaving never moves the deadline.
        public static readonly TimeSpan ChatLifetime = TimeSpan.FromDays(7);

        private const string OneGroupMessage =
            "You can only run one group at a time. Dissolve your current "
            + "group before creating another.";

        // GET /Group
        public async Task<IActionResult> Index()
        {
            if (!IsLoggedIn()) return RedirectToAction("Login", "Account");

            var groups = await _context.Groups
                .Include(g => g.Creator)
                .Include(g => g.Members)
                .Where(g => g.Status != "Dissolved"
                    && (g.ChatExpiresAt == null || g.ChatExpiresAt > DateTime.UtcNow))
                .OrderByDescending(g => g.CreatedAt)
                .ToListAsync();

            // Drives the header button on Index: Create Group or My Group.
            ViewBag.ActiveGroupID = IsStudent()
                ? (await FindActiveCreatedGroupAsync(GetUserID()))?.GroupID
                : null;

            return View(groups);
        }

        // GET /Group/Create
        public async Task<IActionResult> Create()
        {
            if (!IsLoggedIn()) return RedirectToAction("Login", "Account");
            if (!IsStudent()) return StudentsOnly();

            var existing = await FindActiveCreatedGroupAsync(GetUserID());
            if (existing != null)
            {
                TempData["Error"] = OneGroupMessage;
                return RedirectToAction(nameof(Details), new { id = existing.GroupID });
            }

            return View();
        }

        // POST /Group/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(
            string name, string category, string? description, int maxMembers)
        {
            if (!IsLoggedIn()) return RedirectToAction("Login", "Account");
            if (!IsStudent()) return StudentsOnly();

            // Every error below re-shows the form with what the student typed.
            ViewData["Name"] = name;
            ViewData["Category"] = category;
            ViewData["Description"] = description;
            ViewData["MaxMembers"] = maxMembers;

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(category)
                || maxMembers < 2 || maxMembers > 50)
            {
                TempData["Error"] = "Please fill in all required fields correctly.";
                return View();
            }

            if (!_allowedCategories.Contains(category))
            {
                TempData["Error"] = "Invalid category selected.";
                return View();
            }

            if (await _moderation.ContainsProhibitedAsync(name)
                || await _moderation.ContainsProhibitedAsync(description))
            {
                TempData["Error"] = "Please remove inappropriate language from the group name or description.";
                return View();
            }

            var userId = GetUserID();
            var now = DateTime.UtcNow;

            // Authoritative check: the GET guard only hides the form.
            var existing = await FindActiveCreatedGroupAsync(userId);
            if (existing != null)
            {
                TempData["Error"] = OneGroupMessage;
                return RedirectToAction(nameof(Details), new { id = existing.GroupID });
            }

            var group = new Group
            {
                CreatorID = userId,
                Name = name.Trim(),
                Category = category,
                Description = description?.Trim(),
                MaxMembers = maxMembers,
                CreatedAt = now,
                ChatExpiresAt = now.Add(ChatLifetime)
            };
            _context.Groups.Add(group);
            await _context.SaveChangesAsync();

            // Creator counts as first member
            _context.GroupMembers.Add(new GroupMember
            {
                GroupID = group.GroupID,
                UserID = userId
            });
            await _context.SaveChangesAsync();

            return RedirectToAction(nameof(Details), new { id = group.GroupID });
        }

        // GET /Group/Details/{id}
        public async Task<IActionResult> Details(int id)
        {
            if (!IsLoggedIn()) return RedirectToAction("Login", "Account");

            var group = await _context.Groups
                .Include(g => g.Creator)
                .Include(g => g.Members).ThenInclude(m => m.User)
                .FirstOrDefaultAsync(g => g.GroupID == id);

            if (group == null) return NotFound();

            var userId = GetUserID();
            var isMember = group.Members.Any(m => m.UserID == userId);

            ViewBag.IsMember = isMember;
            ViewBag.IsCreator = group.CreatorID == userId;
            ViewBag.UserID = userId;

            // Load last 50 messages in chronological order for members only
            ViewBag.Messages = isMember && group.Status != "Dissolved"
                ? (await _context.GroupMessages
                    .Where(m => m.GroupID == id)
                    .Include(m => m.Sender)
                    .OrderByDescending(m => m.SentAt)
                    .Take(50)
                    .ToListAsync())
                    .AsEnumerable()
                    .Reverse()
                    .ToList()
                : null;

            return View(group);
        }

        // POST /Group/Join/{id}
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Join(int id)
        {
            if (!IsLoggedIn()) return RedirectToAction("Login", "Account");
            if (!IsStudent()) return StudentsOnly();

            var group = await _context.Groups
                .Include(g => g.Members)
                .FirstOrDefaultAsync(g => g.GroupID == id);

            if (group == null) return NotFound();

            if (group.Status != "Open"
                || (group.ChatExpiresAt.HasValue && group.ChatExpiresAt <= DateTime.UtcNow))
            {
                TempData["Error"] = "This group is not open for new members.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var userId = GetUserID();
            if (group.Members.Any(m => m.UserID == userId))
            {
                TempData["Error"] = "You are already in this group.";
                return RedirectToAction(nameof(Details), new { id });
            }

            _context.GroupMembers.Add(new GroupMember { GroupID = id, UserID = userId });
            await _context.SaveChangesAsync();
            var actualCount = await _context.GroupMembers.CountAsync(m => m.GroupID == id);
            if (actualCount >= group.MaxMembers && group.Status == "Open")
            {
                group.Status = "Full";
                await _context.SaveChangesAsync();
            }

            return RedirectToAction(nameof(Details), new { id });
        }

        // POST /Group/Leave/{id}
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Leave(int id)
        {
            if (!IsLoggedIn()) return RedirectToAction("Login", "Account");
            if (!IsStudent()) return StudentsOnly();

            var group = await _context.Groups.FindAsync(id);
            if (group == null) return NotFound();

            var userId = GetUserID();
            if (group.CreatorID == userId)
            {
                TempData["Error"] = "Creators cannot leave. Dissolve the group instead.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var membership = await _context.GroupMembers
                .FirstOrDefaultAsync(m => m.GroupID == id && m.UserID == userId);

            if (membership == null)
            {
                TempData["Error"] = "You are not a member of this group.";
                return RedirectToAction(nameof(Details), new { id });
            }

            _context.GroupMembers.Remove(membership);
            if (group.Status == "Full")
                group.Status = "Open";
            await _context.SaveChangesAsync();

            return RedirectToAction(nameof(Index));
        }

        // POST /Group/Dissolve/{id}
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Dissolve(int id)
        {
            if (!IsLoggedIn()) return RedirectToAction("Login", "Account");

            var group = await _context.Groups
                .Include(g => g.Messages)
                .FirstOrDefaultAsync(g => g.GroupID == id);

            if (group == null) return NotFound();
            if (group.CreatorID != GetUserID())
            {
                TempData["Error"] = "Only the group's creator can dissolve it.";
                return RedirectToAction(nameof(Details), new { id });
            }
            if (group.Status == "Dissolved") return RedirectToAction(nameof(Index));

            _context.GroupMessages.RemoveRange(group.Messages);
            group.Status = "Dissolved";
            group.ChatExpiresAt = null;
            await _context.SaveChangesAsync();

            return RedirectToAction(nameof(Index));
        }
    }
}
