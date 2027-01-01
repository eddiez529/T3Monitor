using System.IO;
using Microsoft.Data.Sqlite;

internal static class Fixture
{
    public static void Create(string root, string id)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "environment-id"), id);
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "statev2.sqlite")};Pooling=false");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
PRAGMA journal_mode=WAL;
CREATE TABLE projection_projects (project_id TEXT PRIMARY KEY, title TEXT NOT NULL, workspace_root TEXT NOT NULL, archived_at TEXT, deleted_at TEXT, updated_at TEXT NOT NULL);
            CREATE TABLE scheduled_tasks (task_id TEXT PRIMARY KEY, enabled INTEGER NOT NULL, thread_id TEXT);
            CREATE TABLE orchestration_v2_projection_threads (thread_id TEXT PRIMARY KEY, project_id TEXT NOT NULL, title TEXT NOT NULL, default_provider TEXT NOT NULL, provider_instance_id TEXT, active_provider_thread_id TEXT, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, archived_at TEXT, deleted_at TEXT, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_runs (run_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, ordinal INTEGER NOT NULL, status TEXT NOT NULL, requested_at TEXT NOT NULL, completed_at TEXT, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_subagents (subagent_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, origin TEXT NOT NULL, provider TEXT NOT NULL, provider_instance_id TEXT, child_thread_id TEXT, status TEXT NOT NULL, completion_delivery_state TEXT, started_at TEXT, completed_at TEXT, updated_at TEXT NOT NULL, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_runtime_requests (runtime_request_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL, created_at TEXT NOT NULL, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_provider_threads (provider_thread_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_turn_items (turn_item_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, run_id TEXT, ordinal INTEGER DEFAULT 0, type TEXT NOT NULL, status TEXT NOT NULL, updated_at TEXT, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_messages (message_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, role TEXT NOT NULL, created_at TEXT NOT NULL, payload_json TEXT NOT NULL);
INSERT INTO projection_projects VALUES ('p1','Sample Project','PRIVATE-PATH',NULL,NULL,$now);
INSERT INTO orchestration_v2_projection_threads VALUES ('t1','p1','本地普通线程','codex','codex',NULL,$start,$now,NULL,NULL,'{"modelSelection":{"model":"gpt-6.3-astra"}}');
INSERT INTO orchestration_v2_projection_runs VALUES ('r1','t1',1,'running',$start,NULL,'{}');
INSERT INTO orchestration_v2_projection_messages VALUES ('m1','t1','assistant',$now,'{"text":"PRIVATE-MESSAGE"}');
""";
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$start", DateTimeOffset.UtcNow.AddSeconds(-120).ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public static void Complete(string root)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "statev2.sqlite")};Pooling=false");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE orchestration_v2_projection_runs SET status='completed',completed_at=$now";
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public static void Change(string root)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "statev2.sqlite")};Pooling=false");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE orchestration_v2_projection_threads SET title='更新后的标题' WHERE thread_id='t1'";
        cmd.ExecuteNonQuery();
    }
}
