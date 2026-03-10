using Blog.Backend.Data;
using Blog.Backend.DTOs;
using Blog.Backend.Models;
using Blog.Backend.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Supabase.Gotrue;
using System.Security.Claims;

namespace Blog.Backend.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class PostController : ControllerBase
    {
        private readonly BlogDbContext _context;
        private readonly ILogger<PostController> _logger;
        private readonly AiService _aiService;

        public PostController(
    BlogDbContext context,
    ILogger<PostController> logger,
    Supabase.Client supabase,
    AiService aiService)
        {
            _context = context;
            _logger = logger;
            _supabase = supabase;
            _aiService = aiService;
        }

        // POST: api/Post - Create new post
        [HttpPost]
        [Authorize]
        public async Task<IActionResult> CreatePost([FromBody] CreatePostDto dto)
        {
            try
            {
                var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
                {
                    return Unauthorized("Invalid user token");
                }

                if (string.IsNullOrWhiteSpace(dto.Title))
                    return BadRequest("Title is required");

                if (string.IsNullOrWhiteSpace(dto.Content))
                    return BadRequest("Content is required");

                var now = DateTime.UtcNow;
                var post = new Post
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Title = dto.Title.Trim(),
                    Content = dto.Content.Trim(),
                    ImageUrl = dto.ImageUrl,
                    IsPublic = dto.IsPublic,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                _context.Posts.Add(post);
                await _context.SaveChangesAsync();

                return Ok(new
                {
                    message = "Post created successfully",
                    postId = post.Id
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error creating post");
                return StatusCode(500, new { error = "Server error", details = ex.Message });
            }
        }

        private readonly Supabase.Client _supabase;

        // GET: api/Post/my-posts - Get current user's posts
        [HttpGet("my-posts")]
        [Authorize]
        public async Task<IActionResult> GetMyPosts()
        {
            var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

            var posts = await _context.Posts
                .Include(p => p.User)
                .Where(p => p.UserId == userId)
                .OrderByDescending(p => p.CreatedAt)
                .ToListAsync();

            var postIds = posts.Select(p => p.Id).ToList();

            var likes = await _context.Likes
                .Where(l => postIds.Contains(l.PostId))
                .ToListAsync();

            var comments = await _context.Comments
                .Where(c => postIds.Contains(c.PostId))
                .ToListAsync();

            var result = posts.Select(p => new PostResponseDto
            {
                Id = p.Id,
                Title = p.Title,
                Content = p.Content,
                AuthorId = p.UserId,
                AuthorName = p.User.Username,
                IsPublic = p.IsPublic,
                ImageUrl = p.ImageUrl,
                CreatedAt = p.CreatedAt,
                UpdatedAt = p.UpdatedAt,

                LikesCount = likes.Count(l => l.PostId == p.Id),
                CommentsCount = comments.Count(c => c.PostId == p.Id),
                IsLiked = likes.Any(l => l.PostId == p.Id && l.UserId == userId)
            });

            return Ok(result);
        }

        [HttpGet("user/{userId}")]
        [Authorize]
        public async Task<IActionResult> GetUserPosts(Guid userId)
        {
            try
            {
                var currentUserIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
                Guid? currentUserId = null;

                if (!string.IsNullOrEmpty(currentUserIdClaim) && Guid.TryParse(currentUserIdClaim, out var parsedId))
                {
                    currentUserId = parsedId;
                }

                bool isFollowing = false;

                if (currentUserId.HasValue)
                {
                    isFollowing = await _context.Follows
                        .AnyAsync(f => f.FollowerId == currentUserId.Value && f.FollowingId == userId);
                }

                var query = _context.Posts.Where(p => p.UserId == userId);

                if (currentUserId != userId)
                {
                    query = query.Where(p => p.IsPublic || isFollowing);
                }

                var posts = await query
                    .OrderByDescending(p => p.CreatedAt)
                    .Select(p => new PostResponseDto
                    {
                        Id = p.Id,
                        Title = p.Title,
                        Content = p.Content,
                        IsPublic = p.IsPublic,
                        AuthorId = p.UserId,
                        AuthorName = _context.Users
                            .Where(u => u.Id == p.UserId)
                            .Select(u => u.Username)
                            .FirstOrDefault() ?? "Unknown",

                        CreatedAt = p.CreatedAt,
                        UpdatedAt = p.UpdatedAt,
                        ImageUrl = p.ImageUrl,

                        // 🔥 FIXED
                        LikesCount = _context.Likes.Count(l => l.PostId == p.Id),
                        CommentsCount = _context.Comments.Count(c => c.PostId == p.Id),
                        IsLiked = currentUserId.HasValue && _context.Likes
                            .Any(l => l.PostId == p.Id && l.UserId == currentUserId.Value)
                    })
                    .ToListAsync();

                return Ok(posts);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting user posts");
                return StatusCode(500, new { error = "Server error", details = ex.Message });
            }
        }

        // GET: api/Post/feed - Get feed (public posts + own posts + followed users' private posts)
        [HttpGet("feed")]
        [AllowAnonymous]
        public async Task<IActionResult> GetFeed(
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20)
        {
            try
            {
                Guid userId = Guid.Empty;

                if (User.Identity?.IsAuthenticated == true)
                {
                    var claim = User.FindFirstValue(ClaimTypes.NameIdentifier);
                    Guid.TryParse(claim, out userId);
                }

                List<Guid> followingIds = new();

                if (userId != Guid.Empty)
                {
                    // ✅ Only accepted follows (IsAccepted = true), not pending requests
                    followingIds = await _context.Follows
     .Where(f => f.FollowerId == userId)
     .Select(f => f.FollowingId)
     .ToListAsync();
                }

                var postsQuery = _context.Posts
                    .Include(p => p.User)
                    .Where(p =>
                        p.IsPublic ||                          // all public posts
                        (userId != Guid.Empty && p.UserId == userId) ||  // own posts (public + private)
                        (userId != Guid.Empty && followingIds.Contains(p.UserId))) // followed users' posts
                    .OrderByDescending(p => p.CreatedAt)
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize);

                var posts = await postsQuery.ToListAsync();

                var postIds = posts.Select(p => p.Id).ToList();

                var likes = await _context.Likes
                    .Where(l => postIds.Contains(l.PostId))
                    .ToListAsync();

                var comments = await _context.Comments
                    .Where(c => postIds.Contains(c.PostId))
                    .ToListAsync();

                var result = posts.Select(p => new PostResponseDto
                {
                    Id = p.Id,
                    Title = p.Title,
                    Content = p.Content,
                    AuthorId = p.UserId,
                    AuthorName = p.User.Username,
                    IsPublic = p.IsPublic,
                    ImageUrl = p.ImageUrl,
                    CreatedAt = p.CreatedAt,
                    UpdatedAt = p.UpdatedAt,
                    LikesCount = likes.Count(l => l.PostId == p.Id),
                    CommentsCount = comments.Count(c => c.PostId == p.Id),
                    IsLiked = userId != Guid.Empty &&
                              likes.Any(l => l.PostId == p.Id && l.UserId == userId)
                });

                return Ok(result);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting feed");
                return StatusCode(500, "Error loading feed");
            }
        }

        // GET: api/Post/{id} - Get specific post
        [HttpGet("{id}")]
        [Authorize]
        public async Task<IActionResult> GetPost(Guid id)
        {
            try
            {
                var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
                Guid? currentUserId = null;

                if (!string.IsNullOrEmpty(userIdClaim) && Guid.TryParse(userIdClaim, out var parsedId))
                {
                    currentUserId = parsedId;
                }

                var post = await _context.Posts
                    .Where(p => p.Id == id)
                    .Select(p => new PostResponseDto
                    {
                        Id = p.Id,
                        Title = p.Title,
                        Content = p.Content,
                        AuthorId = p.UserId,
                        AuthorName = _context.Users
                            .Where(u => u.Id == p.UserId)
                            .Select(u => u.Username)
                            .FirstOrDefault() ?? "Unknown",

                        IsPublic = p.IsPublic,
                        ImageUrl = p.ImageUrl,
                        CreatedAt = p.CreatedAt,
                        UpdatedAt = p.UpdatedAt,

                        // 🔥 FIXED
                        LikesCount = _context.Likes.Count(l => l.PostId == p.Id),
                        CommentsCount = _context.Comments.Count(c => c.PostId == p.Id),
                        IsLiked = currentUserId.HasValue && _context.Likes
                            .Any(l => l.PostId == p.Id && l.UserId == currentUserId.Value)
                    })
                    .FirstOrDefaultAsync();

                if (post == null)
                    return NotFound("Post not found");

                return Ok(post);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting post");
                return StatusCode(500, new { error = "Server error", details = ex.Message });
            }
        }

        [HttpGet("comments/{postId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetComments(Guid postId)
        {
            var comments = await _context.Comments
                .Include(c => c.User)
                .Where(c => c.PostId == postId)
                .OrderByDescending(c => c.CreatedAt)
                .Select(c => new
                {
                    c.Id,
                    c.Content,
                    c.CreatedAt,
                    c.UserId,
                    Username = c.User.Username
                })
                .ToListAsync();

            return Ok(comments);
        }

        [HttpPost("comment/{postId}")]
        [Authorize]
        public async Task<IActionResult> AddComment(Guid postId, [FromBody] string content)
        {
            var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

            var comment = new Comment
            {
                Id = Guid.NewGuid(),
                PostId = postId,
                UserId = userId,
                Content = content,
                CreatedAt = DateTime.UtcNow
            };

            _context.Comments.Add(comment);
            await _context.SaveChangesAsync();

            return Ok();
        }


        [HttpDelete("comment/{commentId}")]
        [Authorize]
        public async Task<IActionResult> DeleteComment(Guid commentId)
        {
            var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

            var comment = await _context.Comments.FindAsync(commentId);
            if (comment == null)
                return NotFound();

            if (comment.UserId != userId)
                return Forbid();

            _context.Comments.Remove(comment);
            await _context.SaveChangesAsync();

            return Ok();
        }

        // PUT: api/Post/{id} - Update post
        [HttpPut("{id}")]
        [Authorize]
        public async Task<IActionResult> UpdatePost(Guid id, [FromBody] CreatePostDto dto)
        {
            try
            {
                var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
                {
                    return Unauthorized("Invalid user token");
                }

                var post = await _context.Posts.FindAsync(id);
                if (post == null)
                    return NotFound("Post not found");

                // Only post owner can edit
                if (post.UserId != userId)
                    return Forbid("You can only edit your own posts");

                post.Title = dto.Title.Trim();
                post.Content = dto.Content.Trim();
                post.IsPublic = dto.IsPublic;

                // 🔥 IMPORTANT: Update image ONLY if new one is provided
                if (!string.IsNullOrEmpty(dto.ImageUrl))
                {
                    post.ImageUrl = dto.ImageUrl;
                }

                post.UpdatedAt = DateTime.UtcNow;

                await _context.SaveChangesAsync();

                return Ok(new { message = "Post updated successfully" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating post");
                return StatusCode(500, new { error = "Server error", details = ex.Message });
            }
        }

        [HttpPost("generate-content")]
        [Authorize]
        public async Task<IActionResult> GenerateContent([FromBody] string title)
        {
            if (string.IsNullOrWhiteSpace(title))
                return BadRequest("Title required");

            var content = await _aiService.GeneratePost(title);

            return Ok(new { content });
        }



        [HttpPost("upload-image")]
        [Authorize]
        [ApiExplorerSettings(IgnoreApi = true)] // 🔥 ADD THIS
        public async Task<IActionResult> UploadImage([FromForm] IFormFile file)
        {
            if (file == null || file.Length == 0)
                return BadRequest("No file uploaded");

            try
            {
                var fileName = $"{Guid.NewGuid()}{Path.GetExtension(file.FileName)}";

                using var ms = new MemoryStream();
                await file.CopyToAsync(ms);
                var bytes = ms.ToArray();

                var bucket = _supabase.Storage.From("post-images");

                await bucket.Upload(bytes, fileName);

                var publicUrl = bucket.GetPublicUrl(fileName);

                return Ok(new { url = publicUrl });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Upload failed");
                return StatusCode(500, ex.Message);
            }
        }

        // DELETE: api/Post/{id} - Delete post
        [HttpDelete("{id}")]
        [Authorize]
        public async Task<IActionResult> DeletePost(Guid id)
        {
            try
            {
                var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
                {
                    return Unauthorized("Invalid user token");
                }

                var post = await _context.Posts.FindAsync(id);
                if (post == null)
                    return NotFound("Post not found");

                // Only post owner can delete
                if (post.UserId != userId)
                    return Forbid("You can only delete your own posts");

                _context.Posts.Remove(post);
                await _context.SaveChangesAsync();

                return Ok(new { message = "Post deleted successfully" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error deleting post");
                return StatusCode(500, new { error = "Server error", details = ex.Message });
            }
        }
    }
}