using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

namespace InspectPlusNamespace
{
	public class DebugModeEntry
	{
        [Serializable]
        public class SerializedData
        {
            public bool IsExpanded;
            public bool ForceShowNestedVariables;
            public string SearchTerm;

            [SerializeReference]
            public List<SerializedData> Variables;
            [SerializeReference]
            public SerializedData EnumerableRoot;
        }

        protected readonly struct UndoableEditScope : IDisposable
        {
            private readonly DebugModeEntry entry;
            private readonly bool autoRefreshOnDispose;
            private readonly Object modifiedPrefabInstance;

            public UndoableEditScope(DebugModeEntry entry, bool autoRefreshOnDispose = true)
            {
                this.entry = entry;
                this.autoRefreshOnDispose = autoRefreshOnDispose;
                modifiedPrefabInstance = null;

                for (DebugModeEntry parent = entry.parent; parent != null; parent = parent.parent)
                {
                    if (parent.Obj is not Object parentObj || parentObj == null)
                        continue;

                    Undo.RecordObject(parentObj, "Change Value");
                    if (parentObj is Component component)
                        Undo.RecordObject(component.gameObject, "Change Value"); // Required for at least name and tag properties

                    if (PrefabUtility.IsPartOfPrefabInstance(parentObj))
                        modifiedPrefabInstance = parentObj;

                    return;
                }
            }

            public void Dispose()
            {
                // Required for prefab modifications (without this, Redo doesn't work for prefab variables)
                if (modifiedPrefabInstance != null)
                    PrefabUtility.RecordPrefabInstancePropertyModifications(modifiedPrefabInstance);

                if (autoRefreshOnDispose)
                    entry.Refresh();

                // If parent object is a struct, apply the parent to its own parent because the parent object is a boxed copy of the original object
                if (entry.parent?.Obj is ValueType)
                    entry.parent.SetValue(entry.parent.Obj);
            }
        }

		protected bool m_isExpanded;
		public bool IsExpanded
		{
			get { return m_isExpanded; }
			set
			{
				if( m_isExpanded == value )
					return;

				m_isExpanded = value;
				if( m_isExpanded )
					Refresh();
				else
				{
					Obj = null;
					forceShowNestedVariables = false;
					PoolLists();
					RefreshLabel();
				}
			}
		}

		public VariableGetterHolder Variable;
		public object Obj;
		protected DebugModeEntry parent;
		protected readonly GUIContent guiContent = new();
		protected string primitiveValue;

		protected DebugModeEnumerableEntry enumerableRoot;
		protected List<DebugModeEntry> variables;
		private bool forceShowNestedVariables;

		private string searchTerm;

		private static readonly Stack<List<DebugModeEntry>> pool = new Stack<List<DebugModeEntry>>( 32 );

		public DebugModeEntry( DebugModeEntry parent )
		{
			this.parent = parent;
		}

		public void SetSearchTerm( string searchTerm )
		{
			if( searchTerm == string.Empty )
				searchTerm = null;

			if( this.searchTerm != searchTerm )
			{
				this.searchTerm = searchTerm;
				RefreshLabel();
			}
		}

		public void Refresh()
		{
			RefreshInternal();
			RefreshLabel();
		}

		protected virtual void RefreshInternal()
		{
			if( m_isExpanded )
			{
				Type prevType = Obj != null ? Obj.GetType() : null;
				Obj = Variable.Get( parent != null ? parent.Obj : null );

				if( Obj == null || Obj.Equals( null ) )
					PoolLists();
				else
				{
					if( Obj.GetType() != prevType )
						PoolLists();

					// Cache ToString() values of primitives since they won't change until next Refresh
					primitiveValue = null;
					if( Obj.GetType().IsPrimitiveUnityType() )
						primitiveValue = Obj.ToString();
					else if( Obj is Type runtimeType )
						primitiveValue = Utilities.stringBuilder.Clear().AppendType( runtimeType ).ToString();

					if( Obj is IEnumerable && !( Obj is Transform ) )
					{
						if( enumerableRoot == null )
							enumerableRoot = new DebugModeEnumerableEntry( this ) { Variable = new VariableGetterHolder( "(IEnumerable) Elements", Obj.GetType(), null, null ) };

						enumerableRoot.Refresh();
					}
					else if( enumerableRoot != null )
					{
						enumerableRoot.PoolLists();
						enumerableRoot = null;
					}

                    if (Obj is Object || Obj is not IEnumerable || (Obj is not ICollection && Obj.GetType().GetGenericArgumentFor(typeof(ICollection<>)) == null)) // Display only the enumerable elements of ICollections
					{
						if( variables == null )
						{
							VariableGetterHolder[] childGetters = Utilities.GetFilteredVariablesForObject( Obj );
							variables = PopList( childGetters.Length );
							for( int i = 0; i < childGetters.Length; i++ )
								variables.Add( new DebugModeEntry( this ) { Variable = childGetters[i] } );

                            if (InspectPlusSettings.Instance.SortDebugModeEntriesByName)
                                variables.Sort((e1, e2) => e1.Variable.CompareTo(e2.Variable));
						}

						for( int i = 0; i < variables.Count; i++ )
							variables[i].Refresh();
					}
				}
			}
		}

		private void RefreshLabel()
		{
			guiContent.text = Variable.description;

			/// If <see cref="Obj"/>'s Type is different than <see cref="VariableGetterHolder.type"/>, it's useful to show it in Inspector so that we can see exactly what we're inspecting.
			bool showObjType = Obj != null && Obj is not Object && Obj.GetType() != Variable.type;
			if( showObjType || !string.IsNullOrEmpty( searchTerm ) )
			{
				StringBuilder sb = Utilities.stringBuilder.Clear().Append( Variable.description );
				if( showObjType )
					sb.Append( " -> " ).AppendType( Obj.GetType() );

				if( !string.IsNullOrEmpty( searchTerm ) )
					sb.Append( " [Search: " ).Append( searchTerm ).Append( ']' );

				guiContent.text = sb.ToString();
			}
		}

		public void DrawOnGUI( bool flattenChildren = false )
		{
			if( flattenChildren )
			{
				IsExpanded = true;
				searchTerm = parent?.searchTerm;
			}
			else
			{
				if( !string.IsNullOrEmpty( parent?.searchTerm ) && !guiContent.text.ContainsIgnoreCase( parent.searchTerm ) )
					return;
			}

			if( m_isExpanded )
			{
				if( !flattenChildren && !DrawFoldout() )
				{
					IsExpanded = false;
					GUIUtility.ExitGUI();
				}
				else
				{
					if( !flattenChildren )
						EditorGUI.indentLevel++;

					if( parent == null || !DrawValueOnGUI() || forceShowNestedVariables )
					{
						if( forceShowNestedVariables )
							EditorGUI.indentLevel++;

						if( enumerableRoot != null )
							enumerableRoot.DrawOnGUI( variables == null ); // If only the enumerable elements exist, flatten them

						if( variables != null )
						{
							for( int i = 0; i < variables.Count; i++ )
								variables[i].DrawOnGUI();
						}

						if( forceShowNestedVariables )
							EditorGUI.indentLevel--;
					}

					if( !flattenChildren )
						EditorGUI.indentLevel--;
				}
			}
			else
			{
				if( DrawFoldout() )
				{
					IsExpanded = true;
					GUIUtility.ExitGUI();
				}
			}
		}

        private bool DrawFoldout()
        {
            Rect rect = GUILayoutUtility.GetRect(EditorGUIUtility.fieldWidth, EditorGUIUtility.fieldWidth, EditorGUIUtility.singleLineHeight, EditorGUIUtility.singleLineHeight, EditorStyles.foldout);
            bool isExpanded = EditorGUI.Foldout(rect, m_isExpanded, guiContent, true, EditorStyles.foldout);
            if (Event.current.type == EventType.MouseDown && Event.current.button == 1 && rect.Contains(Event.current.mousePosition))
            {
                GenericMenu menu = new();
                FillContextMenu(menu);
                menu.ShowAsContext();
            }

            return isExpanded;
        }

        protected virtual void FillContextMenu(GenericMenu menu)
        {
            menu.AddItem(new GUIContent("Search"), false, () => StringInputDialog.Show("Enter search term:", searchTerm, SetSearchTerm));
            if (!string.IsNullOrEmpty(searchTerm))
                menu.AddItem(new GUIContent("Reset Search"), false, () => SetSearchTerm(null));

            if (Obj != null && Obj is not ValueType)
                menu.AddItem(new GUIContent("Set to Null"), false, () => SetValue(null));

            if (parent is DebugModeEnumerableEntry enumerableParent && !enumerableParent.Obj.GetType().IsArray)
                menu.AddItem(new GUIContent("Remove"), false, () => enumerableParent.RemoveEntry(this));

            /// <see cref="enumerableRoot"/> is flattened, copy its context menu here.
            if (enumerableRoot != null && variables == null)
                enumerableRoot.FillContextMenu(menu);
        }

		private bool DrawValueOnGUI()
		{
			EditorGUI.BeginChangeCheck();

			object newValue = Obj;
			if( Obj == null || Obj.Equals( null ) )
			{
				if( typeof( Object ).IsAssignableFrom( Variable.type ) )
					newValue = EditorGUILayout.ObjectField( GUIContent.none, null, Variable.type, true );
				else
					EditorGUILayout.LabelField( "Null" );
			}
			else if( Obj is Object )
			{
				Type objType = Obj.GetType();
				if( typeof( Object ).IsAssignableFrom( Variable.type ) && Variable.type.IsAssignableFrom( objType ) )
					objType = Variable.type;

				EditorGUI.EndChangeCheck(); /// Toggling <see cref="forceShowNestedVariables"/> shouldn't count as a change
				Rect pickerRect = EditorGUILayout.GetControlRect( false, EditorGUIUtility.singleLineHeight );
				float indentation = EditorGUI.IndentedRect( pickerRect ).x - pickerRect.x;
				forceShowNestedVariables = EditorGUI.Foldout( new Rect( pickerRect.x, pickerRect.y, pickerRect.height + indentation, pickerRect.height ), forceShowNestedVariables, GUIContent.none, true );

				EditorGUI.BeginChangeCheck();
				pickerRect.xMin += pickerRect.height + 2f;
				newValue = EditorGUI.ObjectField( pickerRect, (Object) Obj, objType, true );

				Event ev = Event.current;
				if( ev.type == EventType.MouseDown && ev.button == 1 && GUILayoutUtility.GetLastRect().Contains( ev.mousePosition ) )
				{
					GenericMenu menu = new GenericMenu();
					MenuItems.OnObjectRightClicked( menu, (Object) Obj );
					menu.ShowAsContext();

					GUIUtility.ExitGUI();
				}
			}
			else if( Obj is bool )
				newValue = EditorGUILayout.ToggleLeft( GUIContent.none, (bool) Obj );
			else if( Obj is int )
				newValue = EditorGUILayout.DelayedIntField( GUIContent.none, (int) Obj );
			else if( Obj is float )
				newValue = EditorGUILayout.DelayedFloatField( GUIContent.none, (float) Obj );
            else if (Obj is string stringValue)
            {
                // If String contains multiple lines, use flexible TextArea to render it. Otherwise, use a single-line TextField to render it. This way, the input can be submitted with Enter for single-line strings.
                if (stringValue?.IndexOf('\n') >= 0)
                    newValue = EditorGUILayout.TextArea(stringValue);
                else
                    newValue = EditorGUILayout.DelayedTextField(GUIContent.none, stringValue);
            }
			else if( Obj is double )
				newValue = EditorGUILayout.DelayedDoubleField( GUIContent.none, (double) Obj );
			else if( Obj is long )
				newValue = EditorGUILayout.LongField( GUIContent.none, (long) Obj );
            else if (Obj is decimal _decimal)
                newValue = decimal.TryParse(EditorGUILayout.DelayedTextField(GUIContent.none, _decimal.ToString(CultureInfo.InvariantCulture)), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsedDecimal) ? parsedDecimal : _decimal;
			else if( Obj is Vector3 )
				newValue = EditorGUILayout.Vector3Field( GUIContent.none, (Vector3) Obj );
			else if( Obj is Vector2 )
				newValue = EditorGUILayout.Vector2Field( GUIContent.none, (Vector2) Obj );
			else if( Obj is Vector3Int )
				newValue = EditorGUILayout.Vector3IntField( GUIContent.none, (Vector3Int) Obj );
			else if( Obj is Vector2Int )
				newValue = EditorGUILayout.Vector2IntField( GUIContent.none, (Vector2Int) Obj );
			else if( Obj is Vector4 )
				newValue = EditorGUILayout.Vector4Field( GUIContent.none, (Vector4) Obj );
			else if( Obj is Quaternion )
				newValue = Quaternion.Euler( EditorGUILayout.Vector3Field( GUIContent.none, ( (Quaternion) Obj ).eulerAngles ) ); // Edit Quaternions as Euler angles
            else if (Obj is Enum @enum)
            {
                if (Attribute.IsDefined(@enum.GetType(), typeof(FlagsAttribute)))
                    newValue = EditorGUILayout.EnumFlagsField(GUIContent.none, @enum);
                else
                    newValue = EditorGUILayout.EnumPopup(GUIContent.none, @enum);
            }
			else if( Obj is Color )
				newValue = EditorGUILayout.ColorField( GUIContent.none, (Color) Obj );
			else if( Obj is Color32 )
				newValue = (Color32) EditorGUILayout.ColorField( GUIContent.none, (Color32) Obj );
			else if( Obj is LayerMask ) // Credit: http://answers.unity.com/answers/1387522/view.html
				newValue = InternalEditorUtility.ConcatenatedLayersMaskToLayerMask( EditorGUILayout.MaskField( InternalEditorUtility.LayerMaskToConcatenatedLayersMask( (LayerMask) Obj ), InternalEditorUtility.layers ) );
			else if( Obj is Rect )
				newValue = EditorGUILayout.RectField( GUIContent.none, (Rect) Obj );
			else if( Obj is Bounds )
				newValue = EditorGUILayout.BoundsField( GUIContent.none, (Bounds) Obj );
			else if( Obj is RectInt )
				newValue = EditorGUILayout.RectIntField( GUIContent.none, (RectInt) Obj );
			else if( Obj is BoundsInt )
				newValue = EditorGUILayout.BoundsIntField( GUIContent.none, (BoundsInt) Obj );
			else if( Obj is AnimationCurve )
				newValue = EditorGUILayout.CurveField( GUIContent.none, (AnimationCurve) Obj );
			else if( Obj is Gradient )
				newValue = PasteBinWindow.gradientField.Invoke( null, new object[] { GUIContent.none, (Gradient) Obj, null } );
			else if( primitiveValue != null ) // Variable is primitive
			{
                EditorGUILayout.TextArea(primitiveValue);

				EditorGUI.EndChangeCheck();
				return true;
			}
			else
			{
				EditorGUI.EndChangeCheck();
				return false;
			}

			if( EditorGUI.EndChangeCheck() )
			{
                SetValue(newValue);
				GUIUtility.ExitGUI();
			}

			return true;
		}

        protected void SetValue(object value)
        {
            using var _ = new UndoableEditScope(this);

            if (!ReferenceEquals(Obj, value) && value != null && (Obj == null || Obj.GetType() != value.GetType()))
                PoolLists();

            Obj = value;
            Variable.Set(parent?.Obj, value);
        }

		protected List<DebugModeEntry> PopList( int preferredSize = 8 )
		{
			if( pool.Count > 0 )
				return pool.Pop();

			return new List<DebugModeEntry>( preferredSize );
		}

		public void PoolLists()
		{
			if( enumerableRoot != null )
			{
				enumerableRoot.PoolLists();
				enumerableRoot = null;
			}

			if( variables != null )
			{
				for( int i = 0; i < variables.Count; i++ )
					variables[i].PoolLists();

				pool.Push( variables );

				variables.Clear();
				variables = null;
			}
		}

        public SerializedData Serialize()
        {
            return new SerializedData()
            {
                IsExpanded = IsExpanded,
                ForceShowNestedVariables = forceShowNestedVariables,
                SearchTerm = searchTerm,
                Variables = variables?.ConvertAll((e) => e.Serialize()),
                EnumerableRoot = enumerableRoot?.Serialize(),
            };
        }

        public void Deserialize(SerializedData data)
        {
            forceShowNestedVariables = data.ForceShowNestedVariables;
            searchTerm = data.SearchTerm;
            IsExpanded = data.IsExpanded;

            Refresh();

            if (variables != null && data.Variables != null)
            {
                for (int i = 0; i < variables.Count && i < data.Variables.Count; i++)
                    variables[i].Deserialize(data.Variables[i]);
            }

            if (enumerableRoot != null && data.EnumerableRoot != null)
                enumerableRoot.Deserialize(data.EnumerableRoot);
        }
	}

    public class DebugModeEnumerableEntry : DebugModeEntry
    {
        public DebugModeEnumerableEntry(DebugModeEntry parent) : base(parent)
        {
        }

        protected override void FillContextMenu(GenericMenu menu)
        {
            base.FillContextMenu(menu);

            if (Obj is IList && !Obj.GetType().IsArray)
                menu.AddItem(new GUIContent("Add Element"), false, AddNewElement);
        }

        protected override void RefreshInternal()
        {
            if (m_isExpanded)
            {
                Obj = parent.Obj;
                variables ??= PopList(Obj is ICollection collection ? collection.Count : 8);

                if (Obj is IList list)
                {
                    // Add new entries to variables if there aren't enough entries
                    Type elementType = GetElementType();
                    for (int i = variables.Count; i < list.Count; i++)
                        GetEntryAtIndex(i, elementType);

                    PoolExcessiveVariables(list.Count);
                }
                else if (Obj is IDictionary dictionary)
                {
                    int index = 0;
                    IDictionaryEnumerator enumerator = dictionary.GetEnumerator();
                    while (enumerator.MoveNext())
                        GetEntryAtIndex(index++, typeof(DictionaryEntry)).Obj = enumerator.Entry;

                    PoolExcessiveVariables(index);
                }
                else
                {
                    int index = 0;
                    foreach (object element in (IEnumerable)Obj)
                        GetEntryAtIndex(index++, typeof(object)).Obj = element;

                    PoolExcessiveVariables(index);
                }

                for (int i = 0; i < variables.Count; i++)
                    variables[i].Refresh();
            }
        }

        private DebugModeEntry GetEntryAtIndex(int index, Type variableType)
        {
            if (index >= variables.Count)
                variables.Add(new(this) { Variable = new(index + ":", variableType, _ => GetElementAt(index), (_, value) => SetElementAt(index, value)) });

            return variables[index];
        }

        public void RemoveEntry(DebugModeEntry entry)
        {
            RemoveElementAt(variables.IndexOf(entry));
        }

        private void PoolExcessiveVariables(int count)
        {
            for (int i = variables.Count - 1; i >= count; i--)
            {
                variables[i].PoolLists();
                variables.RemoveAt(i);
            }
        }

        private Type GetElementType()
        {
            Type enumerableType = Obj.GetType();
            if (enumerableType.IsArray && enumerableType.GetArrayRank() == 1)
                return enumerableType.GetElementType();
            else if (enumerableType.IsGenericType)
                return enumerableType.GetGenericArguments()[0];
            else
                return typeof(object);
        }

        private object GetElementAt(int index)
        {
            if (Obj is IList list)
                return list[index];

            return variables[index].Obj;
        }

        private void SetElementAt(int index, object value)
        {
            if (Obj is IList list)
                list[index] = value;
            else if (Obj is IDictionary dictionary)
            {
                IDictionaryEnumerator enumerator = dictionary.GetEnumerator();
                for (int i = 0; i <= index; i++)
                    enumerator.MoveNext();

                DictionaryEntry oldEntry = enumerator.Entry;
                DictionaryEntry newEntry = (DictionaryEntry)value;
                if (!oldEntry.Key.Equals(newEntry.Key))
                    dictionary.Remove(oldEntry.Key);

                dictionary[newEntry.Key] = newEntry.Value;
            }
            else if (Obj.GetType().GetGenericArgumentFor(typeof(ISet<>)) != null)
            {
                int i = 0;
                foreach (object element in (IEnumerable)Obj)
                {
                    if (index == i++)
                    {
                        Obj.GetType().GetMethod("Remove", BindingFlags.Public | BindingFlags.Instance).Invoke(Obj, new object[] { element });
                        break;
                    }
                }

                Obj.GetType().GetMethod("Add", BindingFlags.Public | BindingFlags.Instance).Invoke(Obj, new object[] { value });
            }

            Refresh();
        }

        private void RemoveElementAt(int index)
        {
            using var _ = new UndoableEditScope(this);

            if (Obj is IList list)
                list.RemoveAt(index);
            else if (Obj is IDictionary dictionary)
                dictionary.Remove(((DictionaryEntry)variables[index].Obj).Key);
            else if (Obj.GetType().GetGenericArgumentFor(typeof(ISet<>)) != null)
                Obj.GetType().GetMethod("Remove", BindingFlags.Public | BindingFlags.Instance).Invoke(Obj, new object[] { variables[index].Obj });
        }

        private void AddNewElement()
        {
            using var _ = new UndoableEditScope(this);

            if (Obj is IList list)
            {
                Type elementType = GetElementType();
                if (typeof(Object).IsAssignableFrom(elementType))
                    list.Add(null);
                else if (elementType == typeof(string))
                    list.Add(string.Empty);
                else
                {
                    if (list.Count > 0 && list[^1] != null)
                        elementType = list[^1].GetType();

                    if (elementType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null)
                        list.Add(Activator.CreateInstance(elementType, true));
                    else
                        list.Add(FormatterServices.GetUninitializedObject(elementType));
                }
            }
        }
    }
}
