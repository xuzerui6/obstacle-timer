using System.Text.Json;
using Microsoft.Data.Sqlite;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;
public sealed partial class Store
{
    public List<T> NativeStates<T>(){using var cmd=db.CreateCommand();cmd.CommandText="SELECT json FROM native_capture_states ORDER BY rowid";return ReadJsonRows<T>(cmd);}
    public T? NativeLink<T>(string recording){using var cmd=db.CreateCommand();cmd.CommandText="SELECT json FROM native_recording_links WHERE id=$id";cmd.Parameters.AddWithValue("$id",recording);return cmd.ExecuteScalar() is string json?JsonSerializer.Deserialize<T>(json,Wire.Json):default;}
    public void SaveNativeState(object row,string id,int version,SqliteTransaction? tx=null){
        if(tx==null){using var own=db.BeginTransaction();SaveNativeState(row,id,version,own);own.Commit();return;}
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="INSERT INTO native_capture_states VALUES($id,$version,$json) ON CONFLICT(id) DO UPDATE SET version=$version,json=$json";
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$version",version);cmd.Parameters.AddWithValue("$json",JsonSerializer.Serialize(row,Wire.Json));cmd.ExecuteNonQuery();
        Log("nativeCaptureState",row,tx,"native-capture-"+id+"-"+version);
    }
    public void SaveNativeLink(object row,string recording,string heat){
        using var tx=db.BeginTransaction();using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="INSERT INTO native_recording_links VALUES($id,$heat,$json); UPDATE native_recordings SET heat_id=$heat WHERE id=$id";
        cmd.Parameters.AddWithValue("$id",recording);cmd.Parameters.AddWithValue("$heat",heat);cmd.Parameters.AddWithValue("$json",JsonSerializer.Serialize(row,Wire.Json));cmd.ExecuteNonQuery();Log("nativeRecordingAssociated",row,tx);tx.Commit();
    }
}
